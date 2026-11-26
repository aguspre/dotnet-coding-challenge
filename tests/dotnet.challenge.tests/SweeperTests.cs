using dotnet.challenge.api.Background;
using dotnet.challenge.api.Services;
using dotnet.challenge.data.Cache;
using dotnet.challenge.data.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace dotnet.challenge.tests;

public class SweeperTests
{
    [Fact]
    public async Task Sweeper_OnTick_ExpiresOverdueReservationsAndRestoresStock()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var products = new SimpleObjectCache<Guid, Product>();
        var reservations = new SimpleObjectCache<Guid, Reservation>();
        var inventory = new InventoryService(products, reservations, timeProvider);

        var product = await inventory.CreateProductAsync("Widget", 5);
        var (_, reservation) = await inventory.TryReserveAsync(product.Id, 3, ttlSeconds: 1);

        var sweepSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var spyInventory = new SignalingInventoryService(inventory, () => sweepSignal.TrySetResult());

        using var sweeper = new ReservationExpirySweeper(
            spyInventory,
            timeProvider,
            NullLogger<ReservationExpirySweeper>.Instance);

        await sweeper.StartAsync(CancellationToken.None);
        try
        {
            timeProvider.Advance(TimeSpan.FromSeconds(2));

            var completed = await Task.WhenAny(sweepSignal.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            completed.Should().Be(sweepSignal.Task, "sweeper should execute a sweep on timer tick");

            // Inspect raw caches directly to confirm the sweeper itself (not lazy GET) performed the transition.
            var storedProduct = await products.GetAsync(product.Id);
            var storedReservation = await reservations.GetAsync(reservation!.Id);

            storedProduct!.Stock.Should().Be(5);
            storedReservation!.Status.Should().Be(ReservationStatus.Expired);
        }
        finally
        {
            await sweeper.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Sweeper_WhenSweepThrows_LogsAndContinuesSubsequentTicks()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var calls = 0;
        var secondTickReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var flakyInventory = new CallbackInventoryService(() =>
        {
            var attempt = Interlocked.Increment(ref calls);
            if (attempt == 1)
            {
                throw new InvalidOperationException("Transient sweep failure");
            }

            secondTickReached.TrySetResult();
            return Task.CompletedTask;
        });

        using var sweeper = new ReservationExpirySweeper(
            flakyInventory,
            timeProvider,
            NullLogger<ReservationExpirySweeper>.Instance);

        await sweeper.StartAsync(CancellationToken.None);
        try
        {
            timeProvider.Advance(ReservationExpirySweeper.Interval);
            await WaitUntilAsync(() => Volatile.Read(ref calls) >= 1, TimeSpan.FromSeconds(5));

            timeProvider.Advance(ReservationExpirySweeper.Interval);
            var completed = await Task.WhenAny(secondTickReached.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            completed.Should().Be(secondTickReached.Task, "sweeper must recover after a failed sweep");
        }
        finally
        {
            await sweeper.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Sweeper_StopAsync_CompletesGracefullyWithoutHanging()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var inventory = new CallbackInventoryService(() => Task.CompletedTask);

        using var sweeper = new ReservationExpirySweeper(
            inventory,
            timeProvider,
            NullLogger<ReservationExpirySweeper>.Instance);

        await sweeper.StartAsync(CancellationToken.None);

        var stopTask = sweeper.StopAsync(CancellationToken.None);
        var completed = await Task.WhenAny(stopTask, Task.Delay(TimeSpan.FromSeconds(5)));

        completed.Should().Be(stopTask, "StopAsync must cancel the PeriodicTimer and finish promptly");
        await stopTask;
        sweeper.ExecuteTask!.Status.Should().Be(TaskStatus.RanToCompletion);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("Condition was not met before timeout.");
            }
            await Task.Delay(10);
        }
    }

    private sealed class SignalingInventoryService(IInventoryService inner, Action onAfterSweep) : IInventoryService
    {
        public Task<Product> CreateProductAsync(string name, int stock, CancellationToken ct = default) =>
            inner.CreateProductAsync(name, stock, ct);

        public Task<Product?> GetProductAsync(Guid id, CancellationToken ct = default) =>
            inner.GetProductAsync(id, ct);

        public Task<(ReserveResult Result, Reservation? Reservation)> TryReserveAsync(
            Guid productId, int quantity, int ttlSeconds, CancellationToken ct = default) =>
            inner.TryReserveAsync(productId, quantity, ttlSeconds, ct);

        public Task<Reservation?> GetReservationAsync(Guid id, CancellationToken ct = default) =>
            inner.GetReservationAsync(id, ct);

        public Task<ConfirmResult> ConfirmAsync(Guid reservationId, CancellationToken ct = default) =>
            inner.ConfirmAsync(reservationId, ct);

        public Task<ReleaseResult> ReleaseAsync(Guid reservationId, CancellationToken ct = default) =>
            inner.ReleaseAsync(reservationId, ct);

        public async Task SweepExpiredAsync(CancellationToken ct = default)
        {
            await inner.SweepExpiredAsync(ct);
            onAfterSweep();
        }
    }

    private sealed class CallbackInventoryService(Func<Task> onSweep) : IInventoryService
    {
        public Task<Product> CreateProductAsync(string name, int stock, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Product?> GetProductAsync(Guid id, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<(ReserveResult Result, Reservation? Reservation)> TryReserveAsync(
            Guid productId, int quantity, int ttlSeconds, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Reservation?> GetReservationAsync(Guid id, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ConfirmResult> ConfirmAsync(Guid reservationId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ReleaseResult> ReleaseAsync(Guid reservationId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task SweepExpiredAsync(CancellationToken ct = default) => onSweep();
    }
}
