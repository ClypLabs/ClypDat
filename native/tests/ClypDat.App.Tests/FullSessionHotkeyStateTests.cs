using ClypDat.App.Services;
using ClypDat.Core.Settings;
using Xunit;

namespace ClypDat.App.Tests;

public sealed class FullSessionHotkeyStateTests
{
    [Theory]
    [InlineData("game.exe")]
    [InlineData(null)]
    public void HotkeyStartIsNeverSavedAndEndsWithTheSession(string? key)
    {
        var settings = new AppSettings();
        var state = new FullSessionHotkeyState();
        state.Toggle(settings, key, true);
        Assert.True(state.IsStarted(key));
        Assert.False(settings.FullSessionRecordingEnabled);
        Assert.False(state.IsStarted("other.exe"));
        Assert.False(state.EndUnless(key));
        Assert.True(state.EndUnless("other.exe"));
        Assert.False(state.IsStarted(key));
    }

    [Fact]
    public void HotkeyStartDoesNotRewriteTheGamesRecordingMode()
    {
        var settings = WithProfile(CustomGameSettingsResolver.ManualMode);
        var state = new FullSessionHotkeyState();
        state.Toggle(settings, "game.exe", true);
        Assert.True(state.IsStarted("game.exe"));
        Assert.Equal(CustomGameSettingsResolver.ManualMode, settings.CustomGameSettings["game.exe"].RecordingMode);
        state.Toggle(settings, "game.exe", false);
        Assert.False(state.IsStarted("game.exe"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StoppingASavedSessionStaysOffUnlessUndoneInTheSameSession(bool perGame)
    {
        var settings = perGame ? WithProfile(CustomGameSettingsResolver.FullSessionMode) : new AppSettings { FullSessionRecordingEnabled = true };
        bool Saved() => CustomGameSettingsResolver.Resolve(settings, "game.exe").FullSessionRecordingEnabled;
        var state = new FullSessionHotkeyState();
        state.Toggle(settings, "game.exe", false);
        Assert.False(Saved());
        state.Toggle(settings, "game.exe", true);
        Assert.True(Saved());
        Assert.False(state.IsStarted("game.exe"));

        state.Toggle(settings, "game.exe", false);
        state.End();
        state.Toggle(settings, "game.exe", true);
        Assert.False(Saved());
        Assert.True(state.IsStarted("game.exe"));
    }

    private static AppSettings WithProfile(string mode)
    {
        var settings = new AppSettings();
        settings.CustomGameSettings["game.exe"] = new CustomGameProfile
        {
            Groups = [CustomGameSettingsResolver.RecordingModeGroup], RecordingMode = mode
        };
        return settings;
    }
}
