using System;
using Ruri.Adapters.Dalamud;
using Xunit;

namespace Ruri.Tests;

public sealed class MarketRequestObservationTests
{
    [Fact]
    public void NativeRejectionWithoutAnyPurchaseAttempt_IsRequiredForRecovery()
    {
        var state = Ready();
        var before = state.Read();
        Assert.False(before.ProvesQueryOnlyRejectionSince(before, 123));
        state.RecordResult(123, 0, MarketRequestObservation.QueryRejected);
        Assert.True(state.Read().ProvesQueryOnlyRejectionSince(before, 123));
        Assert.False(state.Read().ProvesQueryOnlyRejectionSince(before, 456));
        state.RecordPurchaseAttempt(); // Includes an attempt whose underlying call throws or returns false.
        Assert.False(state.Read().ProvesQueryOnlyRejectionSince(before, 123));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, MarketRequestObservation.QueryRejected)]
    [InlineData(0, 1)]
    public void OtherResultsAreNotRetryProof(byte count, int error)
    {
        var state = Ready();
        var before = state.Read();
        state.RecordResult(123, count, error);
        Assert.False(state.Read().ProvesQueryOnlyRejectionSince(before, 123));
    }

    [Fact]
    public void WorldRoundTripOrObserverRestart_InvalidatesPriorEvidence()
    {
        var state = Ready();
        var before = state.Read();
        state.SetContext(2);
        state.SetContext(1);
        state.RecordResult(123, 0, MarketRequestObservation.QueryRejected);
        Assert.False(state.Read().ProvesQueryOnlyRejectionSince(before, 123));
        before = state.Read();
        state.SetAvailable(false);
        state.SetAvailable(true);
        state.RecordResult(123, 0, MarketRequestObservation.QueryRejected);
        Assert.False(state.Read().ProvesQueryOnlyRejectionSince(before, 123));
        state.SetContext(0);
        Assert.False(state.Read().IsAvailable);
    }

    [Fact]
    public void SuccessfulResultDoesNotEraseRecentRejectionCooldown()
    {
        var state = Ready();
        state.RecordResult(123, 0, MarketRequestObservation.QueryRejected);
        var rejectionAt = state.Read().LastRejectionAt;
        state.RecordResult(123, 1, 0);
        var now = state.Read();
        Assert.Equal(rejectionAt, now.LastRejectionAt);
        Assert.True(now.QuietTimeRemaining(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5))
                    > TimeSpan.FromSeconds(4));
    }

    private static MarketRequestObservationState Ready()
    {
        var state = new MarketRequestObservationState();
        state.SetContext(1);
        state.SetAvailable(true);
        return state;
    }
}
