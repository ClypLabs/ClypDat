using ClypDat.App.Services;
using Xunit;

namespace ClypDat.App.Tests;

public sealed class ForegroundGameDetectorTests
{
    [Theory]
    [InlineData(true, 4321u, 4321, true)]
    [InlineData(false, 4321u, 4321, false)]
    [InlineData(true, 9999u, 4321, false)]
    [InlineData(true, 0u, 4321, false)]
    public void HeldGameSurvivesMinimiseButNotWindowDeathOrHandleReuse(
        bool windowExists, uint windowProcessId, int detectionProcessId, bool expected)
    {
        Assert.Equal(expected, ForegroundGameDetector.IsHeldGameStillRunning(
            windowExists, windowProcessId, detectionProcessId));
    }

    [Theory]
    [InlineData("RobloxPlayerBeta.exe", "Roblox", "WINDOWSCLIENT", true)]
    [InlineData("Windows10Universal.exe", "Roblox", "ApplicationFrameWindow", true)]
    [InlineData("Windows10Universal.exe", "Another app", "ApplicationFrameWindow", false)]
    [InlineData("RobloxStudioBeta.exe", "Roblox Studio", "Qt5152QWindowIcon", false)]
    public void BundledCatalogRecognisesRoblox(string executable, string title, string windowClass, bool expected)
    {
        var entry = Assert.Single(GameCatalogRules.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "game-catalog.json"))),
            game => game.DisplayName == "Roblox");
        Assert.Equal(expected, entry.Matchers.Any(matcher =>
            GameCatalogRules.Matches(matcher, executable, title, windowClass, 1280, 720)));
    }
}
