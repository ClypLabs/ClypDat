using System.Collections.Concurrent;
using System.Text.Json;
using ClypDat.Core.Settings;

namespace ClypDat.App.Services;

// A Full Session written straight to a network share stalls with the share,
// so it records to a local folder and is copied into the library when it
// closes. Leftovers from a crash or an exit mid-copy move on the next start.
internal static class FullSessionStaging
{
    private const string ManifestName = "target.json";
    private const string PartialSuffix = ".clypdat-partial";
    private const long MinimumFreeBytes = 20L * 1024 * 1024 * 1024;
    private static readonly ConcurrentDictionary<string, byte> Publishing = new(StringComparer.OrdinalIgnoreCase);
    // Folders this process records into. Encoder restarts add files to the
    // same folder, so it must outlive any one file's copy.
    private static readonly ConcurrentDictionary<string, byte> Reserved = new(StringComparer.OrdinalIgnoreCase);
    internal static string DefaultRoot => Path.Combine(AppDataPaths.Root, "full-session-staging");

    private sealed record Manifest(string Folder, string Game);

    internal static string Plan(string finalPath, string game) =>
        PlaybackSession.IsNetworkPath(finalPath) ? Stage(finalPath, game, DefaultRoot) : finalPath;

    internal static string Stage(string finalPath, string game, string root)
    {
        try
        {
            Directory.CreateDirectory(root);
            if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!).AvailableFreeSpace < MinimumFreeBytes) return finalPath;
            var directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            Reserved.TryAdd(directory, 0);
            File.WriteAllText(Path.Combine(directory, ManifestName), JsonSerializer.Serialize(new Manifest(Path.GetDirectoryName(finalPath)!, game)));
            var staged = Path.Combine(directory, Path.GetFileName(finalPath));
            AppLog.Info($"Full Session: recording folder is on a network drive; recording locally and copying it there when the session ends.");
            return staged;
        }
        catch (Exception error)
        {
            AppLog.Error("Full Session staging unavailable; recording straight to the network folder.", error);
            return finalPath;
        }
    }

    internal static bool IsStaged(string path) => IsStaged(path, DefaultRoot);
    internal static bool IsStaged(string path, string root) =>
        File.Exists(Path.Combine(Path.GetDirectoryName(path) ?? "", ManifestName)) &&
        string.Equals(Path.GetFullPath(Path.GetDirectoryName(Path.GetDirectoryName(path)!)!).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

    internal static string? GameOf(string stagedPath)
    {
        try { return Read(Path.GetDirectoryName(stagedPath)!).Game; }
        catch { return null; }
    }

    // Copies under a temporary name first, so an exit mid-copy never leaves a
    // truncated file that looks finished in the library.
    internal static async Task<string> PublishAsync(string stagedPath)
    {
        if (!Publishing.TryAdd(stagedPath, 0)) throw new IOException("This Full Session is already being copied.");
        try
        {
            var directory = Path.GetDirectoryName(stagedPath)!;
            var manifest = Read(directory);
            Directory.CreateDirectory(manifest.Folder);
            var destination = ClipFileNaming.BuildUniquePath(manifest.Folder, Path.GetFileName(stagedPath));
            var partial = destination + PartialSuffix;
            var started = DateTime.UtcNow;
            await Task.Run(() =>
            {
                File.Copy(stagedPath, partial, overwrite: true);
                var marker = FullSessionRecovery.Marker(stagedPath);
                if (File.Exists(marker)) File.Copy(marker, FullSessionRecovery.Marker(destination), overwrite: true);
                File.Move(partial, destination);
                File.Delete(stagedPath);
                FileCleanup.TryDelete(marker);
            }).ConfigureAwait(false);
            AppLog.Info($"Full Session copied to its recording folder in {(DateTime.UtcNow - started).TotalSeconds:0}s: {Path.GetFileName(destination)}.");
            RemoveIfFinished(directory);
            return destination;
        }
        finally { Publishing.TryRemove(stagedPath, out _); }
    }

    internal static async Task SweepAsync(Func<string, string, Task> published) => await SweepAsync(DefaultRoot, published).ConfigureAwait(false);
    internal static async Task SweepAsync(string root, Func<string, string, Task> published)
    {
        if (!Directory.Exists(root)) return;
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            if (Reserved.ContainsKey(directory) || !File.Exists(Path.Combine(directory, ManifestName))) continue;
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if (!MediaProbeService.IsVideoFile(file) || Publishing.ContainsKey(file) || RecordingFileOwnership.IsActive(file)) continue;
                try
                {
                    var game = Read(directory).Game;
                    await published(await PublishAsync(file).ConfigureAwait(false), game).ConfigureAwait(false);
                }
                catch (Exception error) { AppLog.Error($"Full Session left in local staging; will retry next start: {file}", error); }
            }
            RemoveIfFinished(directory);
        }
    }

    private static Manifest Read(string directory) =>
        JsonSerializer.Deserialize<Manifest>(File.ReadAllText(Path.Combine(directory, ManifestName))) ??
        throw new InvalidDataException("Full Session staging manifest is empty.");

    private static void RemoveIfFinished(string directory)
    {
        if (Reserved.ContainsKey(directory)) return;
        try
        {
            if (Directory.EnumerateFiles(directory).Any(file => !string.Equals(Path.GetFileName(file), ManifestName, StringComparison.OrdinalIgnoreCase))) return;
            Directory.Delete(directory, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
