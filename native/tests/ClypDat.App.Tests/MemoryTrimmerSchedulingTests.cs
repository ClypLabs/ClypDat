using ClypDat.App.Services;
using Xunit;

namespace ClypDat.App.Tests;

public sealed class MemoryTrimmerSchedulingTests
{
    [Fact]
    public void DeferredTrimDoesNotPostponeCompactionAfterEditorCloses()
    {
        var lastCompactingTrim = new DateTime(2026, 10, 13, 1, 8, 37, DateTimeKind.Utc);
        var lastDeferredTrim = lastCompactingTrim.AddMinutes(4);
        var editorClosedAndSettled = lastDeferredTrim.AddSeconds(20);
        var (_, deferred) = MemoryTrimmer.ResolveTrimMode(editorOpen: false, gameRunning: false, lowLevelInputHook: false);

        Assert.True(editorClosedAndSettled >=
            MemoryTrimmer.GetNextEligibleTrimUtc(deferred, lastDeferredTrim, lastCompactingTrim));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    public void DeferredAttemptsRemainThrottledDuringPlaybackOrInputHooks(bool editorOpen, bool gameRunning, bool inputHook)
    {
        var lastCompactingTrim = new DateTime(2026, 10, 13, 1, 8, 37, DateTimeKind.Utc);
        var lastDeferredTrim = lastCompactingTrim.AddMinutes(4);
        var (_, deferred) = MemoryTrimmer.ResolveTrimMode(editorOpen, gameRunning, inputHook);

        Assert.Equal(lastDeferredTrim.AddMinutes(3),
            MemoryTrimmer.GetNextEligibleTrimUtc(deferred, lastDeferredTrim, lastCompactingTrim));
    }

    [Fact]
    public void RecentCompactionStillThrottlesTheNextEditorCloseCleanup()
    {
        var lastCompactingTrim = new DateTime(2026, 10, 13, 1, 12, 33, DateTimeKind.Utc);
        var lastDeferredTrim = lastCompactingTrim.AddSeconds(40);
        var (_, deferred) = MemoryTrimmer.ResolveTrimMode(editorOpen: false, gameRunning: false, lowLevelInputHook: false);

        Assert.Equal(lastCompactingTrim.AddMinutes(3),
            MemoryTrimmer.GetNextEligibleTrimUtc(deferred, lastDeferredTrim, lastCompactingTrim));
    }

    [Theory]
    [InlineData(1270, 1170, false)]
    [InlineData(1400, 1170, true)]
    [InlineData(600, 0, true)]
    [InlineData(200, 0, false)]
    public void IdleTrimRepeatsOnlyAfterRealRegrowth(long privateMb, long settledMb, bool expected)
    {
        const long Mb = 1024 * 1024;
        Assert.Equal(expected, MemoryTrimmer.ShouldRequestIdleTrim(privateMb * Mb, settledMb * Mb));
    }
}
