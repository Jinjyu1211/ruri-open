using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class RetainerBellRouteCatalogTests
{
    [Fact]
    public void FindForTerritory_ReturnsTheCurrentMainCityRoute()
    {
        var route = RetainerBellRouteCatalog.FindForTerritory(628);

        Assert.NotNull(route);
        Assert.Equal("Kugane", route.Value.LifestreamCommand);
        Assert.Equal(2000441u, route.Value.BellDataId);
    }

    [Fact]
    public void Fallback_IsLimsaLominsaLowerDecks()
    {
        var route = RetainerBellRouteCatalog.Fallback;

        Assert.Equal(129u, route.TerritoryId);
        Assert.Equal("Limsa Lominsa Lower Decks", route.LifestreamCommand);
        Assert.Equal(2000401u, route.BellDataId);
        Assert.True(RetainerBellRouteCatalog.Routes.Count >= 13);
    }
}
