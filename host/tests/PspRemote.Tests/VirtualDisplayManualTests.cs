using System.Runtime.InteropServices;
using PspRemote.Host;
using Xunit.Abstractions;

namespace PspRemote.Tests;

/// <summary>
/// Needs the SudoVDA driver and briefly adds a monitor to the desktop, so these only run when asked for:
/// set PSPREMOTE_MANUAL_TESTS=1 on a machine with the driver when VirtualDisplay or DisplayModes change.
/// </summary>
public class VirtualDisplayManualTests(ITestOutputHelper output)
{
    private sealed class ManualFactAttribute : FactAttribute
    {
        public ManualFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("PSPREMOTE_MANUAL_TESTS") != "1")
                Skip = "manual: needs the SudoVDA driver and adds a monitor for a few seconds (PSPREMOTE_MANUAL_TESTS=1)";
        }
    }

    private static string? WaitForName(VirtualDisplay display, bool present, int timeoutMs = 8000)
    {
        string? name = null;
        for (int waited = 0; waited < timeoutMs; waited += 100)
        {
            name = DisplayModes.SourceNameForTarget(display.Adapter, display.TargetId);
            if ((name is not null) == present) break;
            Thread.Sleep(100);
        }
        return name;
    }

    [ManualFact]
    public void MonitorSurvivesTheDriverWatchdog_WhileItsOwnerLives()
    {
        var log = new TestLog();
        using VirtualDisplay? display = VirtualDisplay.TryAdd(960, 544, 60, log);
        Assert.NotNull(display);
        Assert.NotNull(WaitForName(display, present: true));
        // The driver drops monitors three seconds after their owner last talked to it.
        Thread.Sleep(5000);
        Assert.NotNull(DisplayModes.SourceNameForTarget(display.Adapter, display.TargetId));
        Assert.False(log.Contains("ping failed"));
    }

    /// <summary>The layout once a monitor removed by the previous test has left the desktop.</summary>
    private static string SettledSummary()
    {
        string summary = DisplayModes.Summary();
        for (int unchanged = 0, waited = 0; unchanged < 10 && waited < 100; waited++)
        {
            Thread.Sleep(100);
            string now = DisplayModes.Summary();
            unchanged = now == summary ? unchanged + 1 : 0;
            summary = now;
        }
        return summary;
    }

    private MonitorUse WaitForUse(VirtualDisplay display, MonitorUse wanted, out string? name)
    {
        MonitorUse use = MonitorUse.Off;
        name = null;
        for (int waited = 0; waited < 8000; waited += 100)
        {
            use = DisplayModes.UseOf(display.Adapter, display.TargetId, out name);
            if (use == wanted) break;
            Thread.Sleep(100);
        }
        output.WriteLine($"{use}: {DisplayModes.Describe()}");
        return use;
    }

    [ManualFact]
    public void MonitorThatWindowsSwitchedOff_BecomesAnExtension_AndTheOtherMonitorsEndUpAsBefore()
    {
        string before = SettledSummary();
        var saved = DisplayModes.QueryActive()!.Value;
        output.WriteLine($"before: {before}");
        using VirtualDisplay? display = VirtualDisplay.TryAdd(960, 544, 60, new TestLog());
        Assert.NotNull(display);
        Assert.Equal(MonitorUse.Extension, WaitForUse(display, MonitorUse.Extension, out _));

        // "PC screen only" (Win+P), which Windows then also recalls for this set of monitors.
        Assert.Equal(0, DisplayModes.ApplyConfig(saved.Paths, saved.PathCount, saved.Modes, saved.ModeCount, save: false));
        Assert.Equal(MonitorUse.Off, WaitForUse(display, MonitorUse.Off, out _));

        output.WriteLine(DisplayModes.MakeExtension(saved, display.Adapter, display.TargetId, () => false));
        Assert.Equal(MonitorUse.Extension, WaitForUse(display, MonitorUse.Extension, out string? name));
        Thread.Sleep(500);
        Assert.Equal(before, DisplayModes.Summary(except: name));
    }

    /// <summary>
    /// What the laptop of the first tester did with the new monitor. The duplicate here spans every connected
    /// monitor, so this one switches on monitors that are connected but off for a few seconds.
    /// </summary>
    [ManualFact]
    public void MonitorThatWindowsDuplicatesOnto_BecomesAnExtension_AndTheOtherMonitorsEndUpAsBefore()
    {
        string before = SettledSummary();
        var saved = DisplayModes.QueryActive()!.Value;
        output.WriteLine($"before: {before}");
        try
        {
            using VirtualDisplay? display = VirtualDisplay.TryAdd(960, 544, 60, new TestLog());
            Assert.NotNull(display);
            Assert.Equal(MonitorUse.Extension, WaitForUse(display, MonitorUse.Extension, out _));

            // "Duplicate" (Win+P).
            Assert.Equal(0, SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, SdcApply | SdcTopologyClone));
            Assert.Equal(MonitorUse.Duplicate, WaitForUse(display, MonitorUse.Duplicate, out _));
            // The view of the desktop that hid the monitor from versions up to 0.2.2.
            Assert.Equal(0, DisplayModes.TargetState(display.Adapter, display.TargetId).Available);

            output.WriteLine(DisplayModes.MakeExtension(saved, display.Adapter, display.TargetId, () => false));
            Assert.Equal(MonitorUse.Extension, WaitForUse(display, MonitorUse.Extension, out string? name));
            Thread.Sleep(500);
            Assert.Equal(before, DisplayModes.Summary(except: name));
        }
        finally
        {
            Thread.Sleep(1500);
            if (DisplayModes.Summary() != before)
                output.WriteLine($"restoring the layout: code {DisplayModes.ApplyConfig(saved.Paths, saved.PathCount, saved.Modes, saved.ModeCount)}");
        }
    }

    private const uint SdcTopologyClone = 0x2, SdcApply = 0x80;

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(uint pathCount, IntPtr paths, uint modeCount, IntPtr modes, uint flags);
}
