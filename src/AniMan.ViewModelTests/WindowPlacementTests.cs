using Bounds = AniMan.WindowPlacement.Bounds;

namespace AniMan.ViewModelTests;

public class WindowPlacementTests
{
    [Theory]
    [InlineData(0x112, 0xF100, 0x20, true)]
    [InlineData(0x112, 0xF100, 0x46, false)] // Alt+F
    [InlineData(0x112, 0xF100, 0, false)]    // bare Alt
    [InlineData(0x112, 0xF010, 0x20, false)] // Move
    [InlineData(0x104, 0xF100, 0x20, false)]
    public void OnlyKeyboardSystemMenuIsIntercepted(int message, int command, int key, bool expected) =>
        WindowPlacement.IsSystemMenuRequest(message, command, key).Should().Be(expected);

    [Theory]
    [InlineData(50, -200, 50, 40)]    // taskbar at the top
    [InlineData(80, 90, 80, 90)]      // ordinary launch
    [InlineData(1500, 80, 1500, 80)]  // spans displays with a reachable title
    [InlineData(-940, 80, 0, 80)]     // only caption buttons visible
    [InlineData(3000, 1800, 920, 380)] // disconnected monitor
    public void StartupKeepsReachableTitlesAndRecoversLostOnes(int x, int y, int left, int top)
    {
        var work = new Bounds { Left = 0, Top = 40, Right = 1920, Bottom = 1080 };
        var window = new Bounds { Left = x, Top = y, Right = x + 1000, Bottom = y + 700 };
        WindowPlacement.CorrectPosition(window, work, 1).Should().Be((left, top));
    }

    [Fact]
    public void OversizedWindowOnSecondaryMonitorKeepsNegativeDesktopCoordinates()
    {
        var work = new Bounds { Left = -1600, Top = -150, Right = 0, Bottom = 800 };
        var window = new Bounds { Left = -1850, Top = -220, Right = 70, Bottom = 860 };
        WindowPlacement.CorrectPosition(window, work, 1.5).Should().Be((-1600, -150));
    }

    [Fact]
    public void MinimumReachableGripScalesWithDpi()
    {
        var work = new Bounds { Right = 1920, Bottom = 1080 };
        var window = new Bounds { Left = 1800, Top = 100, Right = 3100, Bottom = 900 };
        WindowPlacement.CorrectPosition(window, work, 1).Should().Be((1800, 100));
        WindowPlacement.CorrectPosition(window, work, 1.5).Should().Be((620, 100));
    }
}
