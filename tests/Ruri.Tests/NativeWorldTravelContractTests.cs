using Ruri.Adapters.Dalamud;
using Xunit;

namespace Ruri.Tests;

public sealed class NativeWorldTravelContractTests
{
    [Fact]
    public void RequestMatchesTheValidatedOmniToolsAgentContract()
    {
        var created = NativeWorldTravelRequest.TryCreate(
            targetWorldId: 1172,
            currentWorldId: 21,
            out var request);

        Assert.True(created);
        Assert.Equal((uint)1172, request.TargetWorldId);
        Assert.Equal((ushort)1172, request.SetupTargetWorldId);
        Assert.Equal((ushort)21, request.CurrentWorldId);
        Assert.Equal((ulong)1, request.EventKind);
        Assert.Equal(0, request.EventParameter);
        Assert.Equal(76, NativeWorldTravelRequest.WorldToTravelOffset);
        Assert.Equal(
            "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC ?? 48 8B F9 41 0F B7 F0 48 8B 49",
            NativeWorldTravelRequest.SetupWorldTravelInfoSignature);
    }

    [Theory]
    [InlineData(0u, 21)]
    [InlineData(1172u, 0)]
    [InlineData(65536u, 21)]
    public void RequestRejectsIdsThatWouldBeNullOrTruncated(
        uint targetWorldId,
        ushort currentWorldId)
    {
        Assert.False(NativeWorldTravelRequest.TryCreate(
            targetWorldId,
            currentWorldId,
            out _));
    }
}
