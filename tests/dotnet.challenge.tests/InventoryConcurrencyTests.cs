using dotnet.challenge.api.Services;
using dotnet.challenge.data.Entities;
using dotnet.challenge.tests.Fakes;

namespace dotnet.challenge.tests;

public class InventoryConcurrencyTests
{
    [Fact]
    public async Task Reserve_WhenStoreHasLatency_NeverOversells()
    {
        var service = new InventoryService(
            new LatentCache<Guid, Product>(p => p.Clone()),
            new LatentCache<Guid, Reservation>(r => r.Clone()));
        var product = await service.CreateProductAsync("Widget", 10);

        var results = await Task.WhenAll(
            Enumerable.Range(0, 50).Select(_ => service.TryReserveAsync(product.Id, 1, 60)));

        results.Count(r => r.Result == ReserveResult.Success).Should().Be(10);
        (await service.GetProductAsync(product.Id))!.Stock.Should().Be(0);
    }
}
