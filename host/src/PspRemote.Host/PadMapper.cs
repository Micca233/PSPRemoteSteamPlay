using System.Text.Json.Serialization;
using PspRemote.Premo;

namespace PspRemote.Host;

/// <summary>Buttons the PSP reports. L2/R2/L3/R3 come from the PSP's own button-assign feature.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PspInput>))]
public enum PspInput
{
    Cross, Circle, Square, Triangle, L, R, L2, R2, L3, R3, Start, Select, Up, Down, Left, Right,
}

/// <summary>A virtual controller input, named after the DualShock 4 (Xbox 360 equivalents in comments).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PadTarget>))]
public enum PadTarget
{
    None,
    Cross,      // A
    Circle,     // B
    Square,     // X
    Triangle,   // Y
    L1,         // LB
    R1,         // RB
    L2,         // LT
    R2,         // RT
    L3,         // left stick click
    R3,         // right stick click
    Share,      // Back
    Options,    // Start
    PS,         // Guide
    Touchpad,   // DualShock 4 only
    Up, Down, Left, Right,
}

[JsonConverter(typeof(JsonStringEnumConverter<PadType>))]
public enum PadType { DualShock4, Xbox360 }

/// <summary>The "pad" section of config.json.</summary>
public sealed class PadConfig
{
    public PadType Type { get; set; } = PadType.DualShock4;

    /// <summary>PSP button to controller input. SELECT's entry is what a short SELECT tap produces when the shift layer is on.</summary>
    public Dictionary<PspInput, PadTarget> Map { get; set; } = DefaultMap();

    /// <summary>Overrides while SELECT is held (shift layer). Buttons without an entry use <see cref="Map"/>.</summary>
    public Dictionary<PspInput, PadTarget> ShiftMap { get; set; } = DefaultShiftMap();

    /// <summary>Which default map this configuration has been brought up to; see <see cref="Normalize"/>.</summary>
    public int MapVersion { get; set; }

    private const int CurrentMapVersion = 1;

    /// <summary>
    /// ○ sends the controller's ✕ (A) and ✕ sends ○ (B): on the PSPs this was written for (Japan and Asia),
    /// ○ is "confirm" and ✕ is "cancel", while Steam and PC games confirm with ✕ / A.
    /// </summary>
    public static Dictionary<PspInput, PadTarget> DefaultMap() => new()
    {
        [PspInput.Cross] = PadTarget.Circle,
        [PspInput.Circle] = PadTarget.Cross,
        [PspInput.Square] = PadTarget.Square,
        [PspInput.Triangle] = PadTarget.Triangle,
        [PspInput.L] = PadTarget.L1,
        [PspInput.R] = PadTarget.R1,
        [PspInput.L2] = PadTarget.L2,
        [PspInput.R2] = PadTarget.R2,
        [PspInput.L3] = PadTarget.L3,
        [PspInput.R3] = PadTarget.R3,
        [PspInput.Start] = PadTarget.Options,
        [PspInput.Select] = PadTarget.Share,
        [PspInput.Up] = PadTarget.Up,
        [PspInput.Down] = PadTarget.Down,
        [PspInput.Left] = PadTarget.Left,
        [PspInput.Right] = PadTarget.Right,
    };

    public static Dictionary<PspInput, PadTarget> DefaultShiftMap() => new()
    {
        [PspInput.L] = PadTarget.L2,
        [PspInput.R] = PadTarget.R2,
        [PspInput.Start] = PadTarget.PS,
    };

    /// <summary>True when ○ confirms: ○ and ✕ send each other's controller button.</summary>
    [JsonIgnore]
    public bool CircleConfirms =>
        Map.GetValueOrDefault(PspInput.Circle) == PadTarget.Cross && Map.GetValueOrDefault(PspInput.Cross) == PadTarget.Circle;

    /// <summary>Exchanges what ✕ and ○ send.</summary>
    public void SwapCrossAndCircle() =>
        (Map[PspInput.Cross], Map[PspInput.Circle]) = (Map.GetValueOrDefault(PspInput.Circle), Map.GetValueOrDefault(PspInput.Cross));

    /// <summary>
    /// Fills inputs missing from an older or hand-edited config.json with the defaults, and brings a
    /// configuration written before version 0.2.4 up to the current default: there ✕ and ○ sent themselves;
    /// a map that still has exactly that gets them exchanged once. Anything the user chose differently stays.
    /// </summary>
    public void Normalize()
    {
        Map ??= [];
        ShiftMap ??= [];
        foreach (var (input, target) in DefaultMap()) Map.TryAdd(input, target);
        ShiftMap.Remove(PspInput.Select); // SELECT is the shift key itself
        if (MapVersion < 1 && Map[PspInput.Cross] == PadTarget.Cross && Map[PspInput.Circle] == PadTarget.Circle) SwapCrossAndCircle();
        MapVersion = CurrentMapVersion;
    }

    public PadConfig Clone() => new() { Type = Type, Map = new(Map), ShiftMap = new(ShiftMap), MapVersion = MapVersion };
}

[Flags]
internal enum VirtualButtons : uint
{
    None = 0,
    Cross = 1 << 0, Circle = 1 << 1, Square = 1 << 2, Triangle = 1 << 3,
    L1 = 1 << 4, R1 = 1 << 5, L2 = 1 << 6, R2 = 1 << 7, L3 = 1 << 8, R3 = 1 << 9,
    Share = 1 << 10, Options = 1 << 11, PS = 1 << 12, Touchpad = 1 << 13,
    Up = 1 << 14, Down = 1 << 15, Left = 1 << 16, Right = 1 << 17,
}

/// <summary>
/// Controller-neutral report. Axes use the DualShock 4 convention: 0..255, centre 128, Y grows downwards
/// (the PSP's convention too). Triggers are 0 or 255; L2/R2 are also set as buttons.
/// </summary>
internal readonly record struct GamepadReport(
    VirtualButtons Buttons, byte LeftTrigger, byte RightTrigger, byte LX, byte LY, byte RX, byte RY);

/// <summary>
/// Maps PSP pad snapshots to a controller report through the configured button map. With the shift
/// layer on, holding SELECT switches to <see cref="PadConfig.ShiftMap"/> and moves the analog nub to
/// the right stick; a short SELECT tap without a combo still produces SELECT's own mapping.
/// </summary>
internal sealed class PadMapper
{
    public const int TapMaxMs = 300;
    public const int TapPulseMs = 100;

    /// <summary>Stick deflection (out of 127) that counts as using the nub while SELECT is held.</summary>
    private const int StickComboThreshold = 40;

    private static readonly (PadButtons Bit, PspInput Input)[] Inputs =
    [
        (PadButtons.Cross, PspInput.Cross), (PadButtons.Circle, PspInput.Circle),
        (PadButtons.Square, PspInput.Square), (PadButtons.Triangle, PspInput.Triangle),
        (PadButtons.L1, PspInput.L), (PadButtons.R1, PspInput.R),
        (PadButtons.L2, PspInput.L2), (PadButtons.R2, PspInput.R2),
        (PadButtons.L3, PspInput.L3), (PadButtons.R3, PspInput.R3),
        (PadButtons.Start, PspInput.Start),
        (PadButtons.Up, PspInput.Up), (PadButtons.Down, PspInput.Down),
        (PadButtons.Left, PspInput.Left), (PadButtons.Right, PspInput.Right),
    ];

    private bool _selectHeld;
    private long _selectDownAt;
    private bool _comboUsed;
    private long _tapUntil = long.MinValue;
    private PadTarget _tapTarget;

    /// <summary>True while the pulse of a SELECT tap is being held; map again once it is over.</summary>
    public bool TapPulseActive(long nowMs) => nowMs < _tapUntil;

    /// <summary>Time at which the running tap pulse ends.</summary>
    public long TapPulseEnd => _tapUntil;

    public void Reset()
    {
        _selectHeld = false;
        _comboUsed = false;
        _tapUntil = long.MinValue;
    }

    public GamepadReport Map(in PadSnapshot s, PadConfig config, bool shiftLayer, long nowMs)
    {
        bool select = s.Has(PadButtons.Select);
        bool shifted = shiftLayer && select;
        var report = new Builder();

        foreach ((PadButtons bit, PspInput input) in Inputs)
        {
            if (!s.Has(bit)) continue;
            PadTarget target = shifted && config.ShiftMap.TryGetValue(input, out PadTarget shiftTarget)
                ? shiftTarget
                : config.Map.GetValueOrDefault(input);
            report.Press(target);
        }
        if (s.Home || s.HomeLong) report.Press(PadTarget.PS);

        byte lx = s.LX, ly = s.LY, rx = s.RX, ry = s.RY;
        if (shifted)
        {
            if (!_selectHeld)
            {
                _selectDownAt = nowMs;
                _comboUsed = false;
            }
            bool stickUsed = Math.Abs(s.LX - 128) > StickComboThreshold || Math.Abs(s.LY - 128) > StickComboThreshold;
            if ((s.Buttons & ~PadButtons.Select) != 0 || stickUsed) _comboUsed = true;
            (rx, ry) = (lx, ly);
            (lx, ly) = (128, 128);
        }
        else
        {
            if (_selectHeld && !_comboUsed && nowMs - _selectDownAt <= TapMaxMs)
            {
                _tapUntil = nowMs + TapPulseMs;
                _tapTarget = config.Map.GetValueOrDefault(PspInput.Select);
            }
            if (select) report.Press(config.Map.GetValueOrDefault(PspInput.Select)); // shift layer off
        }
        _selectHeld = shifted;
        if (nowMs < _tapUntil) report.Press(_tapTarget);

        return new GamepadReport(report.Buttons, report.LeftTrigger, report.RightTrigger, lx, ly, rx, ry);
    }

    private struct Builder
    {
        public VirtualButtons Buttons;
        public byte LeftTrigger, RightTrigger;

        public void Press(PadTarget target)
        {
            if (target == PadTarget.None) return;
            Buttons |= ToButton(target);
            if (target == PadTarget.L2) LeftTrigger = byte.MaxValue;
            if (target == PadTarget.R2) RightTrigger = byte.MaxValue;
        }
    }

    private static VirtualButtons ToButton(PadTarget target) => target switch
    {
        PadTarget.Cross => VirtualButtons.Cross,
        PadTarget.Circle => VirtualButtons.Circle,
        PadTarget.Square => VirtualButtons.Square,
        PadTarget.Triangle => VirtualButtons.Triangle,
        PadTarget.L1 => VirtualButtons.L1,
        PadTarget.R1 => VirtualButtons.R1,
        PadTarget.L2 => VirtualButtons.L2,
        PadTarget.R2 => VirtualButtons.R2,
        PadTarget.L3 => VirtualButtons.L3,
        PadTarget.R3 => VirtualButtons.R3,
        PadTarget.Share => VirtualButtons.Share,
        PadTarget.Options => VirtualButtons.Options,
        PadTarget.PS => VirtualButtons.PS,
        PadTarget.Touchpad => VirtualButtons.Touchpad,
        PadTarget.Up => VirtualButtons.Up,
        PadTarget.Down => VirtualButtons.Down,
        PadTarget.Left => VirtualButtons.Left,
        PadTarget.Right => VirtualButtons.Right,
        _ => VirtualButtons.None,
    };
}
