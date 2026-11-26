using dotnet.challenge.api.Services;
using dotnet.challenge.data.Cache;
using dotnet.challenge.data.Entities;
using dotnet.challenge.tests.Fakes;
using Microsoft.Extensions.Time.Testing;

namespace dotnet.challenge.tests;

public class ParallelLifecycleTests
{
    private readonly FakeTimeProvider _clock = new();
    private readonly InventoryService _service;

    public ParallelLifecycleTests()
    {
        _service = new InventoryService(
            new LatentCache<Guid, Product>(p => p.Clone()),
            new LatentCache<Guid, Reservation>(r => r.Clone()),
            _clock);
    }

    [Fact]
    public async Task ParallelReleases_RestockOnce()
    {
        var product = await _service.CreateProductAsync("Widget", 5);
        var (_, reservation) = await _service.TryReserveAsync(product.Id, 3, 60);

        var results = await Task.WhenAll(
            Enumerable.Range(0, 20).Select(_ => _service.ReleaseAsync(reservation!.Id)));

        results.Count(r => r == ReleaseResult.Success).Should().Be(1);
        (await _service.GetProductAsync(product.Id))!.Stock.Should().Be(5);
    }

    [Fact]
    public async Task MixedOperationsAroundExpiry_NeverLoseOrDuplicateStock()
    {
        // Small on purpose: every store read costs a timer tick.
        const int initialStock = 12;
        var product = await _service.CreateProductAsync("Widget", initialStock);
        var ids = new List<Guid>();
        for (var i = 0; i < initialStock; i++)
        {
            var (_, reservation) = await _service.TryReserveAsync(product.Id, 1, ttlSeconds: i % 2 == 0 ? 10 : 100);
            ids.Add(reservation!.Id);
        }

        _clock.Advance(TimeSpan.FromSeconds(11));

        var lateReservations = new List<Task<(ReserveResult Result, Reservation? Reservation)>>();
        var operations = new List<Task>();
        for (var i = 0; i < ids.Count; i++)
        {
            operations.Add(_service.ConfirmAsync(ids[i]));
            if (i % 3 == 0)
            {
                operations.Add(_service.ReleaseAsync(ids[i]));
            }

            operations.Add(_service.SweepExpiredAsync());
            lateReservations.Add(_service.TryReserveAsync(product.Id, 1, ttlSeconds: 100));
        }

        await Task.WhenAll(operations.Concat(lateReservations));

        ids.AddRange(lateReservations
            .Select(t => t.Result)
            .Where(r => r.Result == ReserveResult.Success)
            .Select(r => r.Reservation!.Id));

        var held = 0;
        foreach (var id in ids)
        {
            var reservation = (await _service.GetReservationAsync(id))!;
            if (reservation.Status is ReservationStatus.Active or ReservationStatus.Confirmed)
            {
                held += reservation.Quantity;
            }
        }

        var stock = (await _service.GetProductAsync(product.Id))!.Stock;
        stock.Should().BeGreaterThanOrEqualTo(0);
        (stock + held).Should().Be(initialStock);
    }
}
