using System.Text.Json;
using ClypDat.Core.Settings;

namespace ClypDat.App.Services;

// QPC seconds and the kernel boot identity are shared by both processes.
// Wall-clock corrections never move recorded samples or recovered windows.
internal sealed class SpotifyPlaybackHistory
{
    internal sealed record Entry(double Seconds, SpotifyNowPlaying State);
    private sealed record Journal(string Boot, Entry[] Entries, Dictionary<string, double> Pins);
    private readonly object _gate = new();
    private readonly List<Entry> _entries = new();
    private readonly Dictionary<string, double> _pins = new();
    private readonly string _path;
    private readonly string _boot = MonotonicClock.BootId;
    public SpotifyPlaybackHistory(string? path = null)
    {
        _path = path ?? Path.Combine(AppDataPaths.Root, "spotify-history.json");
        try
        {
            if (!File.Exists(_path) || new FileInfo(_path).Length > 16 * 1024 * 1024) return;
            var journal = JsonSerializer.Deserialize<Journal>(File.ReadAllText(_path));
            if (journal is null || journal.Boot != _boot) return;
            _entries.AddRange(journal.Entries);
            foreach (var pin in journal.Pins) _pins[pin.Key] = pin.Value;
        }
        // A crash before an older build flushed the journal leaves it zero-filled.
        // Nothing in it can be recovered; start with an empty history.
        catch (JsonException error) { AppLog.Info($"Spotify history unreadable, starting empty: {error.Message}"); }
        catch (Exception error) { AppLog.Error("Spotify history recovery failed.", error); }
    }
    public void Sample(object? sender, SpotifyNowPlaying state) => Add(MonotonicClock.SharedSeconds, state);
    internal void Add(double seconds, SpotifyNowPlaying state)
    {
        lock (_gate)
        {
            _entries.Add(new(seconds, state));
            var cutoff = seconds - 25 * 60;
            if (_pins.Count > 0) cutoff = Math.Min(cutoff, _pins.Values.Min());
            var first = _entries.FindLastIndex(item => item.Seconds < cutoff);
            if (first > 0) _entries.RemoveRange(0, first);
            Persist();
        }
    }
    public void Pin(string id)
    {
        lock (_gate) { _pins.TryAdd(id, MonotonicClock.SharedSeconds - 25 * 60); Persist(); }
    }
    public void Release(string? id)
    {
        if (id is null) return;
        lock (_gate) { _pins.Remove(id); Persist(); }
    }
    private void Persist()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            // Flushed to disk before the rename: otherwise a crash can commit the
            // rename while the data is still cached, leaving a zero-filled file.
            using (var stream = new FileStream(_path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new Journal(_boot, _entries.ToArray(), new(_pins)));
                stream.Flush(flushToDisk: true);
            }
            // Antivirus and the indexer briefly hold a just-written file, which
            // turns the overwrite into a transient access-denied.
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(_path + ".tmp", _path, true);
                    break;
                }
                catch (Exception error) when (attempt < 4 && error is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(50 * attempt);
                }
            }
        }
        catch (Exception error) { AppLog.Error("Spotify history persistence failed.", error); }
    }
    public SpotifyTimeline Materialize(double start, double duration)
    {
        Entry[] entries;
        lock (_gate) entries = _entries.ToArray();
        var result = new List<SpotifyTimelineSample>();
        var previous = entries.LastOrDefault(item => item.Seconds <= start);
        AddState(previous, start);
        foreach (var entry in entries.Where(item => item.Seconds > start && item.Seconds < start + duration))
        {
            Expire(previous, entry.Seconds);
            AddState(entry, entry.Seconds);
            previous = entry;
        }
        Expire(previous, start + duration);
        return new(SpotifyTimeline.CurrentVersion, result.OrderBy(item => item.OffsetSeconds).ToArray());

        void Expire(Entry? entry, double until)
        {
            if (entry is not null && entry.Seconds + 6 > start && entry.Seconds + 6 < until)
                result.Add(Unavailable(entry.Seconds + 6 - start));
        }
        void AddState(Entry? entry, double at)
        {
            if (entry is null || at - entry.Seconds >= 6 || !entry.State.IsConnected || string.IsNullOrWhiteSpace(entry.State.Track))
            { result.Add(Unavailable(at - start)); return; }
            var state = entry.State;
            var progress = state.Progress?.TotalMilliseconds;
            if (progress is not null && state.IsPlaying) progress += (at - entry.Seconds) * 1000;
            if (progress is not null && state.Duration is { } length) progress = Math.Min(progress.Value, length.TotalMilliseconds);
            result.Add(new(at - start, state.TrackId, state.Track, state.Artist, state.Album,
                state.Duration is { } d ? (int)d.TotalMilliseconds : null, progress is { } p ? (int)p : null,
                state.IsPlaying, null, true, ArtUrl: state.ArtUrl,
                // Only when the account gave no URL: that cover is the better one.
                LocalArtPath: state.ArtUrl is null && SpotifyLocalArt.IsLocalArtPath(state.LocalArtPath) ? state.LocalArtPath : null));
        }
    }
    public SpotifyTimeline Materialize(SpotifySourceWindow source)
    {
        if (source.AudioMappings is not { Count: > 0 } mappings) return Materialize(source.StartSeconds, source.DurationSeconds);
        var samples = new List<SpotifyTimelineSample>();
        foreach (var mapping in mappings.OrderBy(mapping => mapping.OutputStartSeconds))
        {
            if (!double.IsFinite(mapping.SourceStartSeconds) || !double.IsFinite(mapping.DurationSeconds) ||
                !double.IsFinite(mapping.OutputStartSeconds) || mapping.DurationSeconds <= 0 || mapping.OutputStartSeconds < 0) continue;
            samples.AddRange(Materialize(mapping.SourceStartSeconds, mapping.DurationSeconds).Samples
                .Select(sample => sample with { OffsetSeconds = sample.OffsetSeconds + mapping.OutputStartSeconds }));
        }
        return new(SpotifyTimeline.CurrentVersion, samples.OrderBy(sample => sample.OffsetSeconds).ToArray());
    }
    private static SpotifyTimelineSample Unavailable(double offset) => new(offset, null, null, null, null, null, null, false, null, false);
}

internal sealed record SpotifySourceMapping(double SourceStartSeconds, double DurationSeconds, double OutputStartSeconds);
internal sealed record SpotifySourceWindow(double StartSeconds, double DurationSeconds, string BootId,
    IReadOnlyList<SpotifySourceMapping>? AudioMappings = null,
    IReadOnlyList<SpotifySourceMapping>? VideoMappings = null)
{
    // Null denotes legacy metadata; false explicitly withholds precise event
    // placement when new capture provenance could not be retained safely.
    public bool? VideoTimingVerified { get; init; }

    public double MediaSeconds(double sourceSeconds)
    {
        if (AudioMappings is not { Count: > 0 }) return sourceSeconds - StartSeconds;
        foreach (var mapping in AudioMappings)
            if (sourceSeconds >= mapping.SourceStartSeconds && sourceSeconds <= mapping.SourceStartSeconds + mapping.DurationSeconds)
                return mapping.OutputStartSeconds + sourceSeconds - mapping.SourceStartSeconds;
        return double.NaN;
    }

    public double VideoMediaSeconds(double sourceSeconds)
    {
        // Unverified video timing falls back to the audio mapping, which is what
        // every marker used before video mappings existed. NaN here dropped them all.
        if (VideoTimingVerified == false || VideoMappings is not { Count: > 0 }) return MediaSeconds(sourceSeconds);
        foreach (var mapping in VideoMappings)
            if (sourceSeconds >= mapping.SourceStartSeconds && sourceSeconds <= mapping.SourceStartSeconds + mapping.DurationSeconds)
                return mapping.OutputStartSeconds + sourceSeconds - mapping.SourceStartSeconds;
        return double.NaN;
    }
    public static void Save(string root, string clip, DateTime start, double duration)
    {
        var path = LibraryLayout.SidecarPath(root, clip, ".source.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new SpotifySourceWindow(MonotonicClock.ToSharedSeconds(start), duration, MonotonicClock.BootId)));
    }
    public static SpotifySourceWindow? Load(string root, string clip)
    {
        try
        {
            var path = LibraryLayout.SidecarPath(root, clip, ".source.json");
            if (!LibraryPathGuard.IsWithin(root, path) || !File.Exists(path) || new FileInfo(path).Length > 256 * 1024) return null;
            var window = JsonSerializer.Deserialize<SpotifySourceWindow>(File.ReadAllText(path));
            return window?.BootId == MonotonicClock.BootId ? window : null;
        }
        catch { return null; }
    }
}
