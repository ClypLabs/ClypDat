using ClypDat.Core.Settings;
using Xunit;

namespace ClypDat.App.Tests;

public sealed class NightlyAutoBuildSettingsTests
{
    [Fact]
    public void AutoBuildIsOffByDefaultAndUpgradeTurnsItOffOnce()
    {
        Assert.False(new AppSettings().NightlyAutoBuild);
        var settings = new AppSettings { SettingsSchemaVersion = 15, UpdateChannel = "nightly", NightlyAutoBuild = true };
        Assert.True(AppSettingsMigrations.Apply(settings));
        Assert.False(settings.NightlyAutoBuild);
        Assert.Equal("nightly", settings.UpdateChannel);
        settings.NightlyAutoBuild = true;
        Assert.False(AppSettingsMigrations.Apply(settings));
        Assert.True(settings.NightlyAutoBuild);
    }

    [Fact]
    public void AutoBuildUpgradePersistsThroughSettingsLoading() => OscSettingsIntegrationTests.Isolated(() =>
    {
        Assert.True(AppSettingsStore.Save(new AppSettings { SettingsSchemaVersion = 15, NightlyAutoBuild = true }));
        var loaded = AppSettingsStore.Load();
        Assert.False(loaded.NightlyAutoBuild);
        loaded.NightlyAutoBuild = true;
        Assert.True(AppSettingsStore.Save(loaded));
        Assert.True(AppSettingsStore.Load().NightlyAutoBuild);
    });
}
