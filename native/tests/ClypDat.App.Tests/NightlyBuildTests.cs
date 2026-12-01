using System.Text.Json;
using ClypDat.App.Services;
using Xunit;

namespace ClypDat.App.Tests;

public sealed class NightlyBuildTests
{
    [Theory]
    [InlineData("feat(cs2): split rounds\n\nNightly: Rounds show each half.", "new", "Rounds show each half.")]
    [InlineData("fix: clip whole 4K", "fixed", "Clip whole 4K")]
    [InlineData("chore: bump deps\n\nNightly: Behind-the-scenes improvements.", "other", "Behind-the-scenes improvements.")]
    [InlineData("Update readme", "other", "Update readme")]
    public void ChangeUsesNightlyTrailerOrSubject(string message, string kind, string text)
    {
        var change = NightlyBuild.Change(message);
        Assert.NotNull(change);
        Assert.Equal(kind, change!.Kind);
        Assert.Equal(text, change.Text);
    }

    [Fact]
    public void ParseChangesListsNewestFirstAndSkipsMerges()
    {
        using var document = JsonDocument.Parse("""
            {"commits":[
              {"parents":[{}],"commit":{"message":"fix: first"}},
              {"parents":[{},{}],"commit":{"message":"Merge branch"}},
              {"parents":[{}],"commit":{"message":"feat: second"}}
            ]}
            """);
        var changes = NightlyBuild.ParseChanges(document.RootElement);
        Assert.Equal(["Second", "First"], changes.Select(change => change.Text));
    }

    [Theory]
    [InlineData("ahead", true)]
    [InlineData("diverged", true)]
    [InlineData("behind", false)]
    [InlineData("identical", false)]
    public void OnlyNewerCodeIsAnUpdate(string status, bool newer)
    {
        using var document = JsonDocument.Parse($$"""{"status":"{{status}}","commits":[]}""");
        Assert.Equal(newer, NightlyBuild.IsNewer(document.RootElement));
    }

    [Theory]
    [InlineData("2.3.0+0123456789abcdef0123456789abcdef01234567", "0123456789abcdef0123456789abcdef01234567")]
    [InlineData("2.3.0", null)]
    [InlineData("2.3.0+local", null)]
    public void SourceCommitComesFromTheInformationalVersion(string version, string? commit) =>
        Assert.Equal(commit, NightlyBuild.SourceCommitFrom(version));
}
