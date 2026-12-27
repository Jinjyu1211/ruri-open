using Ruri.Core.Market;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class MarketStrategyConfigurationTests
{
    [Fact]
    public void DefaultStrategyIsValueFirst()
    {
        Assert.Equal(AcquisitionStrategy.ValueFirst, new PluginConfiguration().AcquisitionStrategy);
    }
}
