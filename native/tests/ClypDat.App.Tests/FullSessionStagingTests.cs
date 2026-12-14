using ClypDat.App.Services;
using Xunit;

namespace ClypDat.App.Tests;

public sealed class FullSessionStagingTests
{
    [Fact]
    public async Task StagedSessionCopiesIntoItsRecordingFolderAndClearsStaging()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "full-session-staging-tests", Guid.NewGuid().ToString("N"));
        var staging = Path.Combine(root, "staging"); var target = Path.Combine(root, "VODs", "Game");
        try
        {
            var final = Path.Combine(target, "Session - Game.mkv");
            var staged = FullSessionStaging.Stage(final, "Game", staging);
            Assert.NotEqual(final, staged);
            Assert.True(FullSessionStaging.IsStaged(staged, staging));
            Assert.False(FullSessionStaging.IsStaged(final, staging));
            Assert.Equal("Game", FullSessionStaging.GameOf(staged));
            File.WriteAllBytes(staged, [1, 2, 3]);
            Directory.CreateDirectory(target);
            File.WriteAllBytes(final, [9]);

            var published = await FullSessionStaging.PublishAsync(staged);

            Assert.NotEqual(final, published);
            Assert.Equal(target, Path.GetDirectoryName(published));
            Assert.Equal([1, 2, 3], File.ReadAllBytes(published));
            Assert.Empty(Directory.EnumerateFiles(target, "*.clypdat-partial"));
            Assert.False(File.Exists(staged));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SweepMovesLeftoversWithTheirInterruptedMarkerAndSkipsLiveWriters()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "full-session-staging-tests", Guid.NewGuid().ToString("N"));
        var staging = Path.Combine(root, "staging"); var target = Path.Combine(root, "VODs", "Game");
        try
        {
            // Written as a previous process would have left them: no reservation here.
            var crashed = Path.Combine(staging, "crashed", "Session - Game.mkv");
            var live = Path.Combine(staging, "live", "Session - Live.mkv");
            foreach (var path in new[] { crashed, live })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(path)!, "target.json"), $$"""{"Folder":{{System.Text.Json.JsonSerializer.Serialize(target)}},"Game":"Game"}""");
                File.WriteAllBytes(path, [4, 5]);
            }
            File.WriteAllText(FullSessionRecovery.Marker(crashed), "Interrupted Full Session");
            var published = new List<(string Path, string Game)>();
            using (RecordingFileOwnership.Acquire(live))
                await FullSessionStaging.SweepAsync(staging, (path, game) => { published.Add((path, game)); return Task.CompletedTask; });

            var moved = Assert.Single(published);
            Assert.Equal(Path.Combine(target, "Session - Game.mkv"), moved.Path);
            Assert.Equal("Game", moved.Game);
            Assert.True(File.Exists(FullSessionRecovery.Marker(moved.Path)));
            Assert.False(Directory.Exists(Path.GetDirectoryName(crashed)));
            Assert.True(File.Exists(live));
        }
        finally { Directory.Delete(root, true); }
    }
}
