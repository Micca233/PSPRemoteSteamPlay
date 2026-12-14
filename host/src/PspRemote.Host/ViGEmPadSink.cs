using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.DualShock4;
using Nefarius.ViGEm.Client.Targets.Xbox360;
using Nefarius.ViGEm.Client.Targets.Xbox360.Exceptions;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>
/// Feeds PSP pad states into a virtual DualShock 4 or Xbox 360 controller that exists only during a session.
/// The controller type is read at session start; the button map is read on every state.
/// </summary>
internal sealed class ViGEmPadSink : IPadSink, IDisposable
{
    private readonly ViGEmClient? _client;
    private readonly Func<PadConfig> _config;
    private readonly Func<bool> _shiftLayer;
    private readonly IPremoLog _log;
    private readonly object _gate = new();
    private readonly PadMapper _mapper = new();
    private readonly PadPacer _pacer = new();
    private readonly System.Threading.Timer _tapPulseTimer, _pacerTimer;
    private Controller? _controller;
    private PadSnapshot _last;
    private GamepadReport? _submitted;

    /// <param name="client">Null runs without pad injection (driver missing or --no-pad).</param>
    public ViGEmPadSink(ViGEmClient? client, Func<PadConfig> config, Func<bool> shiftLayer, IPremoLog log)
    {
        _client = client;
        _config = config;
        _shiftLayer = shiftLayer;
        _log = log;
        _tapPulseTimer = new System.Threading.Timer(_ => EndTapPulse());
        _pacerTimer = new System.Threading.Timer(_ => ApplyDue());
    }

    /// <summary>True when a ViGEmBus connection exists, i.e. sessions get a virtual controller.</summary>
    public bool Available => _client is not null;

    /// <summary>XInput slot of a virtual Xbox 360 pad; null for a DualShock 4, without a controller or before the driver reported it.</summary>
    public int? UserIndex
    {
        get
        {
            lock (_gate) return _controller?.UserIndex;
        }
    }

    public void OnSessionStart()
    {
        if (_client is null) return;
        lock (_gate)
        {
            RemoveController();
            PadType type = _config().Type;
            try
            {
                _controller = type == PadType.Xbox360 ? new Xbox360(_client.CreateXbox360Controller()) : new DualShock4(_client.CreateDualShock4Controller());
                _mapper.Reset();
                _pacer.Reset();
                _submitted = null;
                _log.Info($"pad: virtual {(type == PadType.Xbox360 ? "Xbox 360" : "DualShock 4")} controller connected");
            }
            catch (Exception e)
            {
                _log.Info($"pad: cannot create the virtual controller: {e.Message}");
            }
        }
    }

    public void OnPad(PadSnapshot s)
    {
        lock (_gate)
        {
            if (_controller is null) return;
            _pacer.Add(s);
        }
        ApplyDue();
    }

    /// <summary>Applies the states whose turn has come (see <see cref="PadPacer"/>) and comes back for the rest.</summary>
    private void ApplyDue()
    {
        lock (_gate)
        {
            long now = Environment.TickCount64;
            while (_controller is not null && _pacer.TryTake(now, out PadSnapshot s))
            {
                _last = s;
                Submit(_controller, now);
            }
            if (_controller is not null && _pacer.DueInMs(now) is int wait) _pacerTimer.Change(Math.Max(1, wait), Timeout.Infinite);
        }
    }

    public void OnSessionEnd()
    {
        lock (_gate) RemoveController();
    }

    public void Dispose()
    {
        lock (_gate) RemoveController();
        _tapPulseTimer.Dispose();
        _pacerTimer.Dispose();
    }

    /// <summary>The pulse of a SELECT tap must end even when no further pad state arrives.</summary>
    private void EndTapPulse()
    {
        lock (_gate)
        {
            if (_controller is not null) Submit(_controller, Environment.TickCount64);
        }
    }

    private void Submit(Controller controller, long nowMs)
    {
        GamepadReport report = _mapper.Map(_last, _config(), _shiftLayer(), nowMs);
        if (_mapper.TapPulseActive(nowMs))
            _tapPulseTimer.Change(Math.Max(1, _mapper.TapPulseEnd - nowMs), Timeout.Infinite);
        if (report == _submitted) return;
        try
        {
            controller.Submit(report);
            _submitted = report;
        }
        catch (Exception e)
        {
            _log.Info($"pad: report failed, removing the virtual controller: {e.Message}");
            RemoveController();
        }
    }

    private void RemoveController()
    {
        Controller? controller = _controller;
        if (controller is null) return;
        _controller = null;
        try
        {
            controller.Disconnect();
            _log.Info("pad: virtual controller removed");
        }
        catch (Exception e)
        {
            _log.Info($"pad: removing the virtual controller failed: {e.Message}");
        }
    }

    private abstract class Controller
    {
        public abstract int? UserIndex { get; }
        public abstract void Submit(in GamepadReport r);
        public abstract void Disconnect();
    }

    private sealed class DualShock4 : Controller
    {
        private static readonly (VirtualButtons Bit, DualShock4Button Button)[] Buttons =
        [
            (VirtualButtons.Cross, DualShock4Button.Cross), (VirtualButtons.Circle, DualShock4Button.Circle),
            (VirtualButtons.Square, DualShock4Button.Square), (VirtualButtons.Triangle, DualShock4Button.Triangle),
            (VirtualButtons.L1, DualShock4Button.ShoulderLeft), (VirtualButtons.R1, DualShock4Button.ShoulderRight),
            (VirtualButtons.L2, DualShock4Button.TriggerLeft), (VirtualButtons.R2, DualShock4Button.TriggerRight),
            (VirtualButtons.L3, DualShock4Button.ThumbLeft), (VirtualButtons.R3, DualShock4Button.ThumbRight),
            (VirtualButtons.Share, DualShock4Button.Share), (VirtualButtons.Options, DualShock4Button.Options),
        ];

        private readonly IDualShock4Controller _pad;

        public DualShock4(IDualShock4Controller pad)
        {
            _pad = pad;
            _pad.AutoSubmitReport = false;
            _pad.Connect();
        }

        public override int? UserIndex => null;

        public override void Submit(in GamepadReport r)
        {
            foreach ((VirtualButtons bit, DualShock4Button button) in Buttons) _pad.SetButtonState(button, (r.Buttons & bit) != 0);
            _pad.SetButtonState(DualShock4SpecialButton.Ps, (r.Buttons & VirtualButtons.PS) != 0);
            _pad.SetButtonState(DualShock4SpecialButton.Touchpad, (r.Buttons & VirtualButtons.Touchpad) != 0);
            _pad.SetDPadDirection(DPad(r.Buttons));
            _pad.SetSliderValue(DualShock4Slider.LeftTrigger, r.LeftTrigger);
            _pad.SetSliderValue(DualShock4Slider.RightTrigger, r.RightTrigger);
            _pad.SetAxisValue(DualShock4Axis.LeftThumbX, r.LX);
            _pad.SetAxisValue(DualShock4Axis.LeftThumbY, r.LY);
            _pad.SetAxisValue(DualShock4Axis.RightThumbX, r.RX);
            _pad.SetAxisValue(DualShock4Axis.RightThumbY, r.RY);
            _pad.SubmitReport();
        }

        public override void Disconnect() => _pad.Disconnect();

        private static DualShock4DPadDirection DPad(VirtualButtons b)
        {
            bool up = (b & VirtualButtons.Up) != 0, down = (b & VirtualButtons.Down) != 0;
            bool left = (b & VirtualButtons.Left) != 0, right = (b & VirtualButtons.Right) != 0;
            if (up && down) up = down = false;
            if (left && right) left = right = false;
            return (up, down, left, right) switch
            {
                (true, _, true, _) => DualShock4DPadDirection.Northwest,
                (true, _, _, true) => DualShock4DPadDirection.Northeast,
                (true, _, _, _) => DualShock4DPadDirection.North,
                (_, true, true, _) => DualShock4DPadDirection.Southwest,
                (_, true, _, true) => DualShock4DPadDirection.Southeast,
                (_, true, _, _) => DualShock4DPadDirection.South,
                (_, _, true, _) => DualShock4DPadDirection.West,
                (_, _, _, true) => DualShock4DPadDirection.East,
                _ => DualShock4DPadDirection.None,
            };
        }
    }

    private sealed class Xbox360 : Controller
    {
        private static readonly (VirtualButtons Bit, Xbox360Button Button)[] Buttons =
        [
            (VirtualButtons.Cross, Xbox360Button.A), (VirtualButtons.Circle, Xbox360Button.B),
            (VirtualButtons.Square, Xbox360Button.X), (VirtualButtons.Triangle, Xbox360Button.Y),
            (VirtualButtons.L1, Xbox360Button.LeftShoulder), (VirtualButtons.R1, Xbox360Button.RightShoulder),
            (VirtualButtons.L3, Xbox360Button.LeftThumb), (VirtualButtons.R3, Xbox360Button.RightThumb),
            (VirtualButtons.Share, Xbox360Button.Back), (VirtualButtons.Options, Xbox360Button.Start),
            (VirtualButtons.PS, Xbox360Button.Guide),
            (VirtualButtons.Up, Xbox360Button.Up), (VirtualButtons.Down, Xbox360Button.Down),
            (VirtualButtons.Left, Xbox360Button.Left), (VirtualButtons.Right, Xbox360Button.Right),
        ];

        private readonly IXbox360Controller _pad;

        public Xbox360(IXbox360Controller pad)
        {
            _pad = pad;
            _pad.AutoSubmitReport = false;
            _pad.Connect();
        }

        public override int? UserIndex
        {
            get
            {
                try { return _pad.UserIndex; }
                catch (Xbox360UserIndexNotReportedException) { return null; }
            }
        }

        public override void Submit(in GamepadReport r)
        {
            foreach ((VirtualButtons bit, Xbox360Button button) in Buttons) _pad.SetButtonState(button, (r.Buttons & bit) != 0);
            _pad.LeftTrigger = r.LeftTrigger;
            _pad.RightTrigger = r.RightTrigger;
            _pad.LeftThumbX = PadState.ToXInputAxis(r.LX, invert: false);
            _pad.LeftThumbY = PadState.ToXInputAxis(r.LY, invert: true);
            _pad.RightThumbX = PadState.ToXInputAxis(r.RX, invert: false);
            _pad.RightThumbY = PadState.ToXInputAxis(r.RY, invert: true);
            _pad.SubmitReport();
        }

        public override void Disconnect() => _pad.Disconnect();
    }
}
