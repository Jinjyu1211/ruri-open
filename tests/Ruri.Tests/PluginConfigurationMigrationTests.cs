using Ruri.Core.Market;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class PluginConfigurationMigrationTests
{
    [Fact]
    public void Apply_UpgradesVersionThreeToSameDataCenterPurchases()
    {
        var configuration = new PluginConfiguration
        {
            Version = 3,
            MarketPurchaseScope = MarketPurchaseScope.CurrentWorld,
        };

        var changed = PluginConfigurationMigration.Apply(configuration);

        Assert.True(changed);
        Assert.Equal(4, configuration.Version);
        Assert.Equal(MarketPurchaseScope.SameDataCenter, configuration.MarketPurchaseScope);
    }

    [Fact]
    public void Apply_PreservesExplicitScopeAfterVersionFour()
    {
        var configuration = new PluginConfiguration
        {
            Version = 4,
            MarketPurchaseScope = MarketPurchaseScope.CurrentWorld,
        };

        var changed = PluginConfigurationMigration.Apply(configuration);

        Assert.False(changed);
        Assert.Equal(MarketPurchaseScope.CurrentWorld, configuration.MarketPurchaseScope);
    }

    [Fact]
    public void Apply_PreservesLegacyConsumableMigration()
    {
        var configuration = new PluginConfiguration
        {
            Version = 2,
            UseConsumables = false,
        };

        PluginConfigurationMigration.Apply(configuration);

        Assert.True(configuration.UseConsumables);
        Assert.Equal(4, configuration.Version);
    }

    [Fact]
    public void Apply_RestoresNullConsumableChoices()
    {
        var configuration = new PluginConfiguration
        {
            Version = 4,
            CraftFood = null!,
            CraftMedicine = null!,
        };

        var changed = PluginConfigurationMigration.Apply(configuration);

        Assert.True(changed);
        Assert.Equal(Ruri.Core.Crafting.CraftingConsumableChoiceMode.Auto, configuration.CraftFood.Mode);
        Assert.Equal(Ruri.Core.Crafting.CraftingConsumableQuality.HqFirst, configuration.CraftMedicine.Quality);
    }
}
