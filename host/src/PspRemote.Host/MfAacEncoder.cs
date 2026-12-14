using System.Runtime.InteropServices;
using NAudio.MediaFoundation;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>
/// Windows' own AAC-LC encoder (the Media Foundation AAC MFT), run in-process. Each 1024-sample block of
/// PCM comes back as one raw AAC frame within a frame or two, so audio leaves the host every 21 ms.
/// ffmpeg's PCM demuxer reads about 85 ms per packet and therefore sends four frames at a time, which
/// drains and refills the PSP's 64-107 ms audio queue on every burst (docs/04 section 5).
/// </summary>
internal sealed class MfAacEncoder : IDisposable
{
    /// <summary>One AAC frame of 16-bit stereo PCM.</summary>
    public const int BlockBytes = AdtsReader.SamplesPerFrame * AacEncoderPipeline.Channels * 2;

    private static readonly Guid AacEncoderClsid = new("93AF0C51-2275-45d2-A35B-F2BA21CAED00");

    /// <summary>The only bit rates the Windows encoder accepts, in bytes per second.</summary>
    private static readonly int[] SupportedBytesPerSecond = [12000, 16000, 20000, 24000];

    private readonly IMFTransform _mft;
    private readonly IMFSample _input;
    private readonly IMFMediaBuffer _inputBuffer;
    private readonly IMFSample _output;
    private readonly IMFMediaBuffer _outputBuffer;
    private long _sampleTime;

    private readonly MFT_OUTPUT_DATA_BUFFER[] _outputBuffers = new MFT_OUTPUT_DATA_BUFFER[1];
    private const long FrameDuration100ns = 10_000_000L * AdtsReader.SamplesPerFrame / AacEncoderPipeline.SampleRate;
    private MfAacEncoder(IMFTransform mft, int outputBufferSize)
    {
        _mft = mft;
        _inputBuffer = MediaFoundationApi.CreateMemoryBuffer(BlockBytes);
        _input = MediaFoundationApi.CreateSample();
        _input.AddBuffer(_inputBuffer);
        _outputBuffer = MediaFoundationApi.CreateMemoryBuffer(outputBufferSize);
        _output = MediaFoundationApi.CreateSample();
        _output.AddBuffer(_outputBuffer);
    }

    /// <summary>Bit rate actually used for a requested one (the encoder supports 96/128/160/192 kbps).</summary>
    public static int ChooseBitrateBps(int requestedBps)
    {
        int best = SupportedBytesPerSecond[0];
        foreach (int bytes in SupportedBytesPerSecond)
            if (bytes * 8 <= Math.Max(requestedBps, SupportedBytesPerSecond[0] * 8)) best = bytes;
        return best * 8;
    }

    /// <summary>Null (and a log line) when the encoder is missing, e.g. on Windows N without the Media Feature Pack.</summary>
    public static MfAacEncoder? TryCreate(int bitrateBps, IPremoLog log, string tag)
    {
        IMFTransform? mft = null;
        try
        {
            MediaFoundationApi.Startup();
            Type type = Type.GetTypeFromCLSID(AacEncoderClsid, throwOnError: true)!;
            mft = (IMFTransform)Activator.CreateInstance(type)!;

            int bitrate = ChooseBitrateBps(bitrateBps);
            var input = new MediaType
            {
                MajorType = MediaTypes.MFMediaType_Audio,
                SubType = AudioSubtypes.MFAudioFormat_PCM,
                SampleRate = AacEncoderPipeline.SampleRate,
                ChannelCount = AacEncoderPipeline.Channels,
                BitsPerSample = 16,
            };
            input.SetUInt32(MediaFoundationAttributes.MF_MT_AUDIO_BLOCK_ALIGNMENT, AacEncoderPipeline.Channels * 2);
            input.SetUInt32(MediaFoundationAttributes.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, AacEncoderPipeline.BytesPerSecond);
            var output = new MediaType
            {
                MajorType = MediaTypes.MFMediaType_Audio,
                SubType = AudioSubtypes.MFAudioFormat_AAC,
                SampleRate = AacEncoderPipeline.SampleRate,
                ChannelCount = AacEncoderPipeline.Channels,
                BitsPerSample = 16,
            };
            output.SetUInt32(MediaFoundationAttributes.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, bitrate / 8);
            output.SetUInt32(MediaFoundationAttributes.MF_MT_AAC_PAYLOAD_TYPE, 0); // raw frames
            output.SetUInt32(MediaFoundationAttributes.MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, 0x29); // AAC profile L2

            mft.SetInputType(0, input.MediaFoundationObject, _MFT_SET_TYPE_FLAGS.None);
            mft.SetOutputType(0, output.MediaFoundationObject, _MFT_SET_TYPE_FLAGS.None);
            mft.GetOutputStreamInfo(0, out MFT_OUTPUT_STREAM_INFO info);
            mft.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, IntPtr.Zero);
            mft.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, IntPtr.Zero);
            log.Info($"{tag}: encoding AAC in-process with the Windows encoder at {bitrate / 1000} kbps");
            return new MfAacEncoder(mft, Math.Max(info.cbSize, 2048));
        }
        catch (Exception e) when (e is COMException or ArgumentException or InvalidCastException or TypeLoadException)
        {
            if (mft is not null) Marshal.ReleaseComObject(mft);
            log.Info($"{tag}: Windows AAC encoder unavailable ({e.Message}); using ffmpeg");
            return null;
        }
    }

    /// <summary>Encodes exactly one <see cref="BlockBytes"/> block; adds the raw AAC frames that became ready (usually one).</summary>
    public void Encode(byte[] block, List<byte[]> frames)
    {
        if (block.Length != BlockBytes) throw new ArgumentException($"expected {BlockBytes} bytes", nameof(block));
        _inputBuffer.Lock(out IntPtr data, out _, out _);
        try
        {
            Marshal.Copy(block, 0, data, BlockBytes);
        }
        finally
        {
            _inputBuffer.Unlock();
        }
        _inputBuffer.SetCurrentLength(BlockBytes);
        _input.SetSampleTime(_sampleTime);
        _input.SetSampleDuration(FrameDuration100ns);
        _sampleTime += FrameDuration100ns;
        _mft.ProcessInput(0, _input, 0);

        MFT_OUTPUT_DATA_BUFFER[] buffers = _outputBuffers;
        while (true)
        {
            _outputBuffer.SetCurrentLength(0);
            buffers[0] = new MFT_OUTPUT_DATA_BUFFER { dwStreamID = 0, pSample = _output };
            int hr = _mft.ProcessOutput(_MFT_PROCESS_OUTPUT_FLAGS.None, 1, buffers, out _);
            if (hr == MediaFoundationErrors.MF_E_TRANSFORM_NEED_MORE_INPUT) return;
            Marshal.ThrowExceptionForHR(hr);
            _outputBuffer.Lock(out IntPtr output, out _, out int length);
            try
            {
                var frame = new byte[length];
                Marshal.Copy(output, frame, 0, length);
                if (length > 0) frames.Add(frame);
            }
            finally
            {
                _outputBuffer.Unlock();
            }
        }
    }

    public void Dispose()
    {
        try { _mft.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_STREAMING, IntPtr.Zero); }
        catch (COMException) { }
        Marshal.ReleaseComObject(_input);
        Marshal.ReleaseComObject(_inputBuffer);
        Marshal.ReleaseComObject(_output);
        Marshal.ReleaseComObject(_outputBuffer);
        Marshal.ReleaseComObject(_mft);
    }
}
