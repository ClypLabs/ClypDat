using System.Diagnostics;
using System.Runtime;

namespace ClypDat.App.Services;

// ClypDat spends most of its life as a background recorder with no window in
// front of the user, and it was sitting on ~800MB of working set while doing
// it. Most of that is not leaked - it is the editor's caches (extracted audio
// chunks at ~5.76MB each, decoded thumbnails) plus a managed heap the GC has
// no reason to shrink while nothing is pressuring it. Correct, and still the
// wrong thing to hold on a machine that is also running a game.
//
// So: once the editor is closed or recording stops, release data the app no
// longer owns and let the GC return it normally. Never evict active pages just
// to reduce Task Manager's working-set number.
public static class MemoryTrimmer
{
    // Set by the view model while the editor is showing. An open editor keeps
    // its caches through a trim and never gets the blocking collection.
    public static volatile bool EditorOpen;

    // Whether a game is actually detected right now. This, not Recording, is
    // what decides whether the real (blocking, compacting) collection can run.
    //
    // Recording alone was too blunt: the buffer is armed for hours whether or
    // not anything is being played, and gating on it meant the full collection
    // effectively never ran - measured privateMb 1252 -> 1262 on an editor
    // close, i.e. nothing reclaimed, because the deferred background GC does
    // not compact the LOH and the LOH is where the 5.76MB audio chunks live.
    // The pause this avoids only matters when there is a game to drop frames
    // in; sitting on the desktop with the editor open, it costs nothing anyone
    // can see.
    public static volatile bool GameRunning;

    // A low-level input hook (PhysicalInputMonitor's fallback when raw input
    // is unavailable) runs on a managed thread, and Windows holds every key
    // and mouse event on the machine until the callback returns. A blocking
    // collection there is input lag in the game, so it keeps the gentle path.
    private static int _lowLevelInputHooks;
    public static void LowLevelInputHookInstalled() => Interlocked.Increment(ref _lowLevelInputHooks);
    public static void LowLevelInputHookReleased() => Interlocked.Decrement(ref _lowLevelInputHooks);
    private static bool LowLevelInputHookActive => Volatile.Read(ref _lowLevelInputHooks) > 0;

    private static int _recording;
    // A compacting gen2 collection suspends managed threads. A transition out
    // of recording is the first safe point to request one, after the replay
    // ring has released its packets.
    public static bool Recording
    {
        get => Volatile.Read(ref _recording) != 0;
        set
        {
            var previous = Interlocked.Exchange(ref _recording, value ? 1 : 0);
            if (previous == 1 && !value) RequestStoppedRecordingTrim();
        }
    }

    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);
    // Trimming is not free, so it is worth doing on a long idle stretch and not
    // worth repeating every half minute after that.
    private static readonly TimeSpan MinimumInterval = TimeSpan.FromMinutes(3);
    // Below this there is nothing meaningful to reclaim and the collection
    // would cost more than it returns. Measured on private bytes, not working
    // set: nothing evicts pages any more, so working set is no longer the
    // number that says whether the process is actually holding memory.
    private const long TrimThresholdBytes = 250L * 1024 * 1024;
    // A tray-resident app sits above the threshold permanently, so the idle
    // pass used to run a blocking, compacting collection every three minutes
    // for days and reclaim the same ~100MB of short-lived garbage each time.
    // Repeat it only once the process has actually grown past its last floor.
    private const long IdleRegrowthBytes = 192L * 1024 * 1024;
    private static long _settledPrivateBytes;
    // IsReplayRecording flips on the view model; the replay ring returns its
    // packets in StopAsync. Those are not ordered against each other, and a
    // collection that runs while the ring is still rooted reclaims nothing.
    private static readonly TimeSpan StopSettleDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan EditorClosedSettleDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan BitmapReleaseFenceTimeout = TimeSpan.FromSeconds(1);

    private static int _started;
    private static readonly AutoResetEvent TrimRequested = new(false);
    private static readonly object RequestGate = new();
    private static DateTime _lastTrimUtc = DateTime.MinValue;
    private static DateTime _lastCompactingTrimUtc = DateTime.MinValue;
    private static readonly TimeSpan FenceRetryDelay = TimeSpan.FromSeconds(5);
    private static DateTime _fenceRetryNotBeforeUtc = DateTime.MinValue;
    private static string? _pendingReason;
    private static int _coalescedRequests;

    public static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        var thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = "ClypDat.MemoryTrimmer",
            Priority = ThreadPriority.BelowNormal
        };
        thread.Start();
    }

    // The periodic pass is the only thing that reclaims anything in the app's
    // normal state, which is "recording, no window open, for hours". Dropping
    // it left the heap to grow until something else forced a collection.
    private static void Loop()
    {
        var nextPeriodicCheckUtc = DateTime.UtcNow + CheckInterval;
        while (true)
        {
            try
            {
                var now = DateTime.UtcNow;
                if (now >= nextPeriodicCheckUtc)
                {
                    nextPeriodicCheckUtc = now + CheckInterval;
                    using var process = Process.GetCurrentProcess();
                    if (ShouldRequestIdleTrim(process.PrivateMemorySize64, Volatile.Read(ref _settledPrivateBytes)))
                    {
                        RequestTrim(EditorOpen ? "idle (editor open)" : "idle");
                    }
                }

                if (TryTakeRequest(now, out var reason, out var coalesced))
                {
                    RunTrim(reason, coalesced);
                    continue;
                }

                var wakeAt = nextPeriodicCheckUtc;
                if (HasPendingRequest())
                {
                    var nextTrimUtc = GetNextEligibleTrimUtc();
                    if (nextTrimUtc < wakeAt) wakeAt = nextTrimUtc;
                }
                var wait = wakeAt - DateTime.UtcNow;
                TrimRequested.WaitOne(wait <= TimeSpan.Zero ? TimeSpan.Zero : wait);
            }
            catch (Exception error)
            {
                AppLog.Error("Memory trim scheduler failed", error);
                TrimRequested.WaitOne(CheckInterval);
            }
        }
    }

    internal static bool ShouldRequestIdleTrim(long privateBytes, long settledPrivateBytes) =>
        privateBytes >= TrimThresholdBytes &&
        (settledPrivateBytes <= 0 || privateBytes - settledPrivateBytes >= IdleRegrowthBytes);

    // Also called directly at the points where a large, known-finished
    // allocation burst just ended (closing the editor, finishing a clip save),
    // rather than waiting out the idle timer for memory we already know is
    // dead.
    public static void RequestTrim(string reason)
    {
        lock (RequestGate)
        {
            if (_pendingReason is not null) _coalescedRequests++;
            _pendingReason = reason;
        }

        TrimRequested.Set();
    }

    private static bool TryTakeRequest(DateTime now, out string reason, out int coalesced)
    {
        reason = string.Empty;
        coalesced = 0;
        if (now < GetNextEligibleTrimUtc()) return false;

        lock (RequestGate)
        {
            if (_pendingReason is null) return false;
            reason = _pendingReason;
            coalesced = _coalescedRequests;
            _pendingReason = null;
            _coalescedRequests = 0;
            return true;
        }
    }

    private static bool HasPendingRequest()
    {
        lock (RequestGate) return _pendingReason is not null;
    }

    private static DateTime GetNextEligibleTrimUtc()
    {
        var (_, deferred) = ResolveTrimMode(EditorOpen, Recording && GameRunning, LowLevelInputHookActive);
        var eligible = GetNextEligibleTrimUtc(deferred, _lastTrimUtc, _lastCompactingTrimUtc);
        return eligible > _fenceRetryNotBeforeUtc ? eligible : _fenceRetryNotBeforeUtc;
    }

    // An optimized background request can collect nothing. It still needs
    // throttling during playback, but must not postpone a settled editor-close
    // cleanup. Only a completed compacting collection starts that cooldown.
    internal static DateTime GetNextEligibleTrimUtc(bool deferred, DateTime lastTrimUtc, DateTime lastCompactingTrimUtc) =>
        (deferred ? lastTrimUtc : lastCompactingTrimUtc) + MinimumInterval;

    private static void RunTrim(string reason, int coalesced)
    {
        try
        {
            _lastTrimUtc = DateTime.UtcNow;
            var stopwatch = Stopwatch.StartNew();
            long beforePrivate;
            using (var before = Process.GetCurrentProcess())
            {
                beforePrivate = before.PrivateMemorySize64;
            }

            var beforeManaged = GC.GetTotalMemory(false);
            var beforeGen2 = GC.CollectionCount(2);
            // A game in the foreground buys the gentle path, and so does an
            // open editor: the blocking compaction measured 99-163ms, which is
            // longer than the 120ms WASAPI buffer, so it was audible as a
            // dropout in whatever clip was playing.
            var editorOpen = EditorOpen;
            var gameRunning = Recording && GameRunning;
            var (clearCaches, deferred) = ResolveTrimMode(editorOpen, gameRunning, LowLevelInputHookActive);

            if (clearCaches)
            {
                AudioChunkCache.Clear();
                BitmapCache.Clear();
                // Visible cards hold their own reference, so this only drops
                // the scrolled-away ones; a hidden Library re-decodes on return.
                CardThumbnailCache.Clear();
                // Cache eviction deliberately keeps a bitmap alive until the
                // compositor no longer uses the previous frame. Wait on this
                // worker, never the UI thread, before asking GC to reclaim it.
                if (!DeferredBitmapDisposal.WaitForReferenceReleaseAsync(BitmapReleaseFenceTimeout).GetAwaiter().GetResult())
                {
                    // The request was already taken; put it back so the GC still
                    // runs once the UI thread has rendered again.
                    lock (RequestGate)
                    {
                        if (_pendingReason is null) _pendingReason = reason;
                        else _coalescedRequests++;
                        _fenceRetryNotBeforeUtc = DateTime.UtcNow + FenceRetryDelay;
                    }
                    AppLog.Info($"Memory cleanup ({reason}) deferred: bitmap render fence not ready; retrying in {FenceRetryDelay.TotalSeconds:0}s.");
                    return;
                }
            }

            // The editor or an input hook can become active while the render
            // fence runs. Use the current policy before any blocking GC.
            editorOpen = EditorOpen;
            gameRunning = Recording && GameRunning;
            (_, deferred) = ResolveTrimMode(editorOpen, gameRunning, LowLevelInputHookActive);

            if (deferred)
            {
                // No blocking, no compaction: a compacting gen2 suspends every
                // managed thread in this process. This queues the work for the
                // background GC instead, which still keeps the heap from
                // growing without bound.
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: false);
            }
            else
            {
                // The audio chunks are 5.76MB byte[] each, so they live on the
                // large object heap, which a normal collection sweeps but never
                // compacts - without this the freed space stays as LOH holes
                // the process keeps reserved from the OS.
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                _lastCompactingTrimUtc = DateTime.UtcNow;
            }

            using var settled = Process.GetCurrentProcess();
            if (!deferred) Volatile.Write(ref _settledPrivateBytes, settled.PrivateMemorySize64);
            // On the deferred path the collection is non-blocking, so it has not
            // run yet at this point - a before/after heap size there prints the
            // same number twice and reads as "the trim reclaimed nothing".
            var managed = deferred
                ? $"managedMb {beforeManaged / (1024 * 1024)} (collection deferred to the background GC - {(editorOpen ? "editor open" : "input hook active")})"
                : $"managedMb {beforeManaged / (1024 * 1024)} -> {GC.GetTotalMemory(false) / (1024 * 1024)}";
            AppLog.Info(
                $"Memory cleanup ({reason}): privateMb {beforePrivate / (1024 * 1024)} -> {settled.PrivateMemorySize64 / (1024 * 1024)}, {managed}, mode={(deferred ? "background" : "compacting")}, gen2Delta={GC.CollectionCount(2) - beforeGen2}, coalesced={coalesced}, elapsedMs={stopwatch.ElapsedMilliseconds}.");
        }
        catch (Exception error)
        {
            AppLog.Error($"Memory trim failed ({reason})", error);
        }
    }

    // The caches are the open clip's working set while the editor is up -
    // clearing them made the next seek or re-open extract its audio all over
    // again - and a blocking collection there is an audible dropout.
    //
    // A game alone no longer buys the gentle path. Capture and encode run in
    // the recorder process, so a pause here costs the game nothing, and
    // deferring made every trim during play reclaim 0MB - the UI sat on
    // ~800MB private for whole sessions. Only a low-level input hook, which
    // would stall the game's input for the length of the pause, still does.
    internal static (bool ClearCaches, bool Deferred) ResolveTrimMode(bool editorOpen, bool gameRunning, bool lowLevelInputHook) =>
        (!editorOpen, editorOpen || (gameRunning && lowLevelInputHook));

    // Closing the editor is often followed straight away by opening the next
    // clip. Trimming at once cost that open its audio chunks, its thumbnail and
    // a blocking collection in the middle of the click, so wait for the
    // Library to actually sit idle first.
    public static void RequestEditorClosedTrim()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(EditorClosedSettleDelay).ConfigureAwait(false);
            if (EditorOpen) return;
            RequestTrim("editor closed");
        });
    }

    private static void RequestStoppedRecordingTrim()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(StopSettleDelay).ConfigureAwait(false);

            // Recording came back before the delay elapsed - leave the heap
            // alone rather than stopping the capture threads we just restarted.
            if (Recording) return;
            RequestTrim("recording stopped");
        });
    }
}
