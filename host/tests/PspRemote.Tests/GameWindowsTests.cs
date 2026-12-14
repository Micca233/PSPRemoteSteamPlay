using PspRemote.Host;

namespace PspRemote.Tests;

public class GameWindowsTests
{
    // shell(1) → steam(10) → steamwebhelper(11), game(20) → game child(21); editor(30) under the shell;
    // steam launched a launcher (40) that started another game (41); orphan(50) whose parent is gone.
    private static readonly Dictionary<int, (int Parent, string Name)> Processes = new()
    {
        [1] = (0, "shell.exe"),
        [10] = (1, "steam.exe"),
        [11] = (10, "steamwebhelper.exe"),
        [12] = (10, "GameOverlayUI.exe"),
        [20] = (10, "game.exe"),
        [21] = (20, "game-renderer.exe"),
        [30] = (1, "editor.exe"),
        [40] = (10, "launcher.exe"),
        [41] = (40, "other.exe"),
        [50] = (999, "orphan.exe"),
    };

    private static WindowFacts Window(int handle, int pid, bool minimized = false) =>
        new(new IntPtr(handle), pid, Visible: true, minimized, Owned: false, ToolWindow: false, Cloaked: false, Width: 800, Height: 600);

    [Theory]
    [InlineData(20, true)]
    [InlineData(21, true)]
    [InlineData(41, true)]
    [InlineData(10, false)] // Steam itself
    [InlineData(11, false)] // Steam's web helper (Big Picture, library)
    [InlineData(12, false)] // overlay, matched case-insensitively
    [InlineData(30, false)] // not started by Steam
    [InlineData(50, false)] // parent unknown
    [InlineData(77, false)] // not in the table
    public void IsGameProcess(int pid, bool expected) => Assert.Equal(expected, GameWindows.IsGameProcess(pid, Processes));

    [Fact]
    public void IsGameProcess_SurvivesParentCycles()
    {
        var looped = new Dictionary<int, (int Parent, string Name)> { [5] = (6, "a.exe"), [6] = (5, "b.exe") };
        Assert.False(GameWindows.IsGameProcess(5, looped));
    }

    [Fact]
    public void Pick_NoGame_ReturnsNull()
    {
        WindowFacts[] windows = [Window(1, 30), Window(2, 11), Window(3, 10)];
        Assert.Null(GameWindows.Pick(windows, new IntPtr(1), Processes));
    }

    [Fact]
    public void Pick_PrefersTheTopmostGameWindow()
    {
        WindowFacts[] windows = [Window(1, 30), Window(2, 11), Window(3, 41), Window(4, 20)];
        Assert.Equal(new IntPtr(3), GameWindows.Pick(windows, new IntPtr(1), Processes)?.Handle);
    }

    [Fact]
    public void Pick_PrefersTheForegroundGameWindowOverZOrder()
    {
        WindowFacts[] windows = [Window(1, 41), Window(2, 20)];
        Assert.Equal(new IntPtr(2), GameWindows.Pick(windows, new IntPtr(2), Processes)?.Handle);
    }

    [Fact]
    public void Pick_IncludesMinimisedGameWindows()
    {
        // Disconnecting minimises the game; reconnecting must find it again.
        WindowFacts[] windows = [Window(1, 30), Window(2, 11), Window(3, 20, minimized: true)];
        WindowFacts? picked = GameWindows.Pick(windows, new IntPtr(2), Processes);
        Assert.Equal(new IntPtr(3), picked?.Handle);
        Assert.True(picked?.Minimized);
    }

    [Fact]
    public void Pick_SkipsWindowsThatAreNotAppWindows()
    {
        WindowFacts game = Window(9, 20);
        WindowFacts[] windows =
        [
            Window(1, 20) with { Visible = false },
            Window(2, 20) with { Owned = true },
            Window(3, 20) with { ToolWindow = true },
            Window(4, 20) with { Cloaked = true },
            Window(5, 20) with { Width = 100 },
            Window(6, 20) with { Height = 50 },
            game,
        ];
        Assert.Equal(game, GameWindows.Pick(windows, new IntPtr(2), Processes));
    }

    [Fact]
    public void Pick_IgnoresAForegroundWindowThatIsNotAGame()
    {
        WindowFacts[] windows = [Window(1, 11), Window(2, 20)];
        Assert.Equal(new IntPtr(2), GameWindows.Pick(windows, new IntPtr(1), Processes)?.Handle);
    }
}
