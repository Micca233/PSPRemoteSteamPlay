using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>Captures what the default playback device plays (WASAPI loopback) and encodes it to AAC.</summary>
public sealed class WasapiAacAudioSource : IAudioSource
{
    private const string Tag = "audio(wasapi)";

    private readonly string _ffmpegPath;
    private readonly Func<bool> _viaFfmpeg;
    private readonly Func<int> _maxBitrateBps;
    private readonly Func<bool> _undoPlaybackVolume;
    private readonly Func<string?> _deviceId;
    private readonly IPremoLog _log;

    /// <param name="viaFfmpeg">Encode with ffmpeg as v0.1.1 did (128 kbps, four frames at a time) instead of in-process; read at every stream start.</param>
    /// <param name="maxBitrateBps">Upper bound for the in-process encoder's bitrate; read at every stream start.</param>
    /// <param name="undoPlaybackVolume">Make the captured level independent of the PC's volume slider (<see cref="PlaybackVolume"/>); read at every stream start.</param>
    /// <param name="deviceId">Playback device to capture (the session's virtual speaker); null captures the default device. Read at every stream start.</param>
    public WasapiAacAudioSource(string ffmpegPath, Func<bool> viaFfmpeg, Func<int> maxBitrateBps, Func<bool> undoPlaybackVolume,
        Func<string?> deviceId, IPremoLog log)
    {
        _ffmpegPath = ffmpegPath;
        _viaFfmpeg = viaFfmpeg;
        _maxBitrateBps = maxBitrateBps;
        _undoPlaybackVolume = undoPlaybackVolume;
        _deviceId = deviceId;
        _log = log;
    }

    public IAsyncEnumerable<EncodedFrame> StartAsync(AudioParams p, Stopwatch clock, CancellationToken ct)
    {
        bool viaFfmpeg = _viaFfmpeg();
        if (!viaFfmpeg) p = p with { BitrateBps = Math.Min(p.BitrateBps, _maxBitrateBps()) };
        return AacEncoderPipeline.RunAsync(_ffmpegPath, p, clock, FeedAsync, Tag, _log, ct, viaFfmpeg);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task FeedAsync(Stream encoderInput, CancellationToken ct)
    {
        LoopbackCapture? capture = LoopbackCapture.TryOpen(_deviceId(), _undoPlaybackVolume(), _log);
        if (capture is null)
        {
            await AacEncoderPipeline.FeedSilenceAsync(encoderInput, ct).ConfigureAwait(false);
            return;
        }
        using (capture)
        {
            await capture.PumpAsync(encoderInput, _log, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Loopback capture of the default render device, converted to 48 kHz / 16-bit / stereo.</summary>
    private sealed class LoopbackCapture : IDisposable
    {
        private readonly MMDevice _device;
        private readonly LowLatencyLoopbackCapture _capture;
        private readonly WasapiOut _keepAlive;
        private readonly BufferedWaveProvider _buffer;
        private readonly IWaveProvider _converted;
        private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim _captured = new(0);
        private readonly bool _undoVolume;
        private bool _captureThreadRaised;
        private float _gain = 1f;
        private long _gainReadAt = long.MinValue / 2;

        private LoopbackCapture(MMDevice device, bool undoVolume)
        {
            _device = device;
            _undoVolume = undoVolume;
            _capture = new LowLatencyLoopbackCapture(device);
            _buffer = new BufferedWaveProvider(_capture.WaveFormat, TimeSpan.FromSeconds(1))
            {
                DiscardOnBufferOverflow = true,
                ReadFully = false,
            };
            ISampleProvider samples = _buffer.ToSampleProvider();
            samples = samples.WaveFormat.Channels switch
            {
                1 => new MonoToStereoSampleProvider(samples),
                2 => samples,
                _ => new MultiplexingSampleProvider([samples], AacEncoderPipeline.Channels), // keeps front left / right
            };
            if (samples.WaveFormat.SampleRate != AacEncoderPipeline.SampleRate)
                samples = new WdlResamplingSampleProvider(samples, AacEncoderPipeline.SampleRate);
            if (undoVolume) samples = new GainSampleProvider(samples, Gain);
            _converted = new SampleToWaveProvider16(samples);

            _capture.DataAvailable += (_, e) =>
            {
                if (!_captureThreadRaised)
                {
                    // NAudio's capture thread runs at normal priority; a late read is harmless with the large
                    // buffer, but the sooner the audio is picked up the more evenly it reaches the PSP.
                    _captureThreadRaised = true;
                    Thread.CurrentThread.Priority = ThreadPriority.Highest;
                }
                _buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
                if (_captured.CurrentCount == 0) _captured.Release();
            };
            _capture.RecordingStopped += (_, e) =>
            {
                if (e.Exception is null) _stopped.TrySetResult();
                else _stopped.TrySetException(e.Exception);
            };

            // Loopback delivers nothing while the device is idle; playing silence keeps packets coming.
            _keepAlive = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: 200);
            _keepAlive.Init(new SilenceProvider(_capture.WaveFormat));
        }

        /// <summary>Null (and a log line) when there is no usable playback device.</summary>
        /// <param name="deviceId">Endpoint to capture; null for the default playback device.</param>
        public static LoopbackCapture? TryOpen(string? deviceId, bool undoVolume, IPremoLog log)
        {
            MMDevice? device = null;
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                device = deviceId is null ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : enumerator.GetDevice(deviceId);
                var capture = new LoopbackCapture(device, undoVolume);
                log.Info($"{Tag}: capturing \"{device.FriendlyName}\" ({capture._capture.WaveFormat})");
                capture.LogVolume(log);
                return capture;
            }
            catch (Exception e) when (e is COMException or InvalidOperationException or NotSupportedException or ArgumentException)
            {
                device?.Dispose();
                log.Info($"{Tag}: no usable playback device ({e.Message}); sending silence instead");
                return null;
            }
        }

        /// <summary>The current compensation for the device's volume slider, re-read every 100 ms.</summary>
        private float Gain()
        {
            long now = Environment.TickCount64;
            if (now - _gainReadAt < 100) return _gain;
            _gainReadAt = now;
            try
            {
                _gain = PlaybackVolume.Compensation(_device.AudioEndpointVolume.MasterVolumeLevel);
            }
            catch (COMException)
            {
                // the device went away; the capture ends by itself
            }
            return _gain;
        }

        private void LogVolume(IPremoLog log)
        {
            try
            {
                AudioEndpointVolume volume = _device.AudioEndpointVolume;
                bool hardware = (volume.HardwareSupport & EEndpointHardwareSupport.Volume) != 0;
                log.Info($"{Tag}: playback volume {volume.MasterVolumeLevelScalar * 100:0}% ({volume.MasterVolumeLevel:0.0} dB){(volume.Mute ? ", muted" : "")}, " +
                    $"volume control reported as {(hardware ? "hardware" : "software")}; " +
                    (_undoVolume
                        ? "the capture is raised by what the volume takes away, so the PSP hears full level whatever it is set to"
                        : "the PSP gets quieter with it (compensation is off)") +
                    (volume.Mute ? "; a muted device gives silence, nothing can be raised" : ""));
            }
            catch (COMException e)
            {
                log.Info($"{Tag}: cannot read the playback volume ({e.Message})");
            }
        }

        /// <summary>
        /// Capture that piled up while the encoder was not reading (ffmpeg starting up, a long stall) is dropped instead
        /// of sent: the PSP plays audio strictly in order, so every millisecond of backlog would stay as extra audio delay.
        /// A shorter delay (a busy host) is passed on; the PSP trims its own queue (docs/04 section 5.1).
        /// </summary>
        private static readonly TimeSpan MaxBacklog = TimeSpan.FromMilliseconds(300);

        public async Task PumpAsync(Stream encoderInput, IPremoLog log, CancellationToken ct)
        {
            _keepAlive.Play();
            _capture.StartRecording();
            int sourceBytesPerSecond = _capture.WaveFormat.AverageBytesPerSecond;
            var pcm = new byte[AacEncoderPipeline.BytesPerSecond / 5];
            while (!ct.IsCancellationRequested)
            {
                if (_stopped.Task.IsCompleted)
                {
                    await _stopped.Task.ConfigureAwait(false); // throws the capture error, if any
                    return;
                }

                TimeSpan backlog = _buffer.BufferedDuration;
                if (backlog > MaxBacklog)
                {
                    _buffer.ClearBuffer();
                    log.Info($"{Tag}: dropped {backlog.TotalMilliseconds:0} ms of captured audio the encoder was not ready for");
                }

                // Convert what has been captured so far; whole output frames only.
                long available = (long)_buffer.BufferedBytes * AacEncoderPipeline.BytesPerSecond / sourceBytesPerSecond;
                int want = (int)Math.Min(available, pcm.Length) & ~3;
                int read = want > 0 ? _converted.Read(pcm, 0, want) : 0;
                if (read > 0)
                {
                    await encoderInput.WriteAsync(pcm.AsMemory(0, read), ct).ConfigureAwait(false);
                    await encoderInput.FlushAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    // Woken by the next capture packet (every ~10 ms); the timeout only re-checks for a stopped capture.
                    await _captured.WaitAsync(100, ct).ConfigureAwait(false);
                }
            }
        }

        public void Dispose()
        {
            try { _capture.StopRecording(); }
            catch (COMException) { } // the device went away
            _capture.Dispose();
            _keepAlive.Dispose();
            _device.Dispose();
        }
    }
}
