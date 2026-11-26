using dotnet.challenge.api.Services;
using dotnet.challenge.data.Cache;
using dotnet.challenge.data.Entities;
using Microsoft.Extensions.Time.Testing;

namespace dotnet.challenge.tests;

public class ReservationLifecycleTests
{
    private const int InitialStock = 5;
    private const int Quantity = 2;
    private const int TtlSeconds = 60;

    private static readonly TimeSpan PastExpiry = TimeSpan.FromSeconds(TtlSeconds + 1);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly InventoryService _service;

    public ReservationLifecycleTests()
    {
        _service = new InventoryService(
            new SimpleObjectCache<Guid, Product>(),
            new SimpleObjectCache<Guid, Reservation>(),
            _clock);
    }

    [Fact]
    public async Task Reserve_StampsUtcTimesFromTheClock()
    {
        var reservation = await ReserveAsync();

        reservation.CreatedAt.Should().Be(_clock.GetUtcNow().UtcDateTime);
        reservation.CreatedAt.Kind.Should().Be(DateTimeKind.Utc);
        reservation.ExpiresAt.Should().Be(reservation.CreatedAt.AddSeconds(TtlSeconds));
    }

    [Fact]
    public async Task Reservation_AtItsExactExpiryInstant_IsStillActive()
    {
        var reservation = await ReserveAsync();

        _clock.Advance(TimeSpan.FromSeconds(TtlSeconds));

        await AssertStateAsync(reservation, ReservationStatus.Active, InitialStock - Quantity);
    }

    [Fact]
    public void IsExpired_SingleArgumentOverload_UsesUtcNow()
    {
        var past = new Reservation { ExpiresAt = DateTime.UtcNow.AddSeconds(-1) };
        var future = new Reservation { ExpiresAt = DateTime.UtcNow.AddSeconds(60) };

        InventoryService.IsExpired(past).Should().BeTrue();
        InventoryService.IsExpired(future).Should().BeFalse();
    }

    [Fact]
    public async Task GetReservation_AfterExpiry_ReportsExpiredWithoutASweep()
    {
        var reservation = await ReserveAsync();

        _clock.Advance(PastExpiry);

        (await _service.GetReservationAsync(reservation.Id))!.Status.Should().Be(ReservationStatus.Expired);
        (await StockAsync(reservation)).Should().Be(InitialStock);
    }

    [Fact]
    public async Task GetProduct_AfterExpiry_ReturnsStockWithoutASweep()
    {
        var reservation = await ReserveAsync();

        _clock.Advance(PastExpiry);

        (await StockAsync(reservation)).Should().Be(InitialStock);
    }

    [Fact]
    public async Task Reserve_ReclaimsStockHeldByExpiredReservations()
    {
        var product = await _service.CreateProductAsync("Widget", 1);
        await _service.TryReserveAsync(product.Id, 1, TtlSeconds);
        _clock.Advance(PastExpiry);

        var (result, _) = await _service.TryReserveAsync(product.Id, 1, TtlSeconds);

        result.Should().Be(ReserveResult.Success);
        (await _service.GetProductAsync(product.Id))!.Stock.Should().Be(0);
    }

    [Fact]
    public async Task Sweep_ExpiresOnlyDueReservations_AndRestocksOnce()
    {
        var product = await _service.CreateProductAsync("Widget", InitialStock);
        var (_, due) = await _service.TryReserveAsync(product.Id, 2, TtlSeconds);
        var (_, later) = await _service.TryReserveAsync(product.Id, 1, TtlSeconds * 10);
        _clock.Advance(PastExpiry);

        await _service.SweepExpiredAsync();
        await _service.SweepExpiredAsync();

        (await _service.GetReservationAsync(due!.Id))!.Status.Should().Be(ReservationStatus.Expired);
        (await _service.GetReservationAsync(later!.Id))!.Status.Should().Be(ReservationStatus.Active);
        (await _service.GetProductAsync(product.Id))!.Stock.Should().Be(InitialStock - 1);
    }

    [Fact]
    public async Task Confirm_IsIdempotent_AndKeepsTheStockSold()
    {
        var reservation = await ReserveAsync();

        (await _service.ConfirmAsync(reservation.Id)).Should().Be(ConfirmResult.Success);
        (await _service.ConfirmAsync(reservation.Id)).Should().Be(ConfirmResult.AlreadyConfirmed);

        await AssertStateAsync(reservation, ReservationStatus.Confirmed, InitialStock - Quantity);
    }

    [Fact]
    public async Task ConfirmedReservation_NeverExpires()
    {
        var reservation = await ReserveAsync();
        await _service.ConfirmAsync(reservation.Id);

        _clock.Advance(PastExpiry);
        await _service.SweepExpiredAsync();

        await AssertStateAsync(reservation, ReservationStatus.Confirmed, InitialStock - Quantity);
    }

    [Fact]
    public async Task Confirm_AfterExpiry_IsRejectedAndRestocks()
    {
        var reservation = await ReserveAsync();
        _clock.Advance(PastExpiry);

        (await _service.ConfirmAsync(reservation.Id)).Should().Be(ConfirmResult.IllegalState);

        await AssertStateAsync(reservation, ReservationStatus.Expired, InitialStock);
    }

    [Fact]
    public async Task Confirm_AfterRelease_IsRejected()
    {
        var reservation = await ReserveAsync();
        await _service.ReleaseAsync(reservation.Id);

        (await _service.ConfirmAsync(reservation.Id)).Should().Be(ConfirmResult.IllegalState);

        await AssertStateAsync(reservation, ReservationStatus.Released, InitialStock);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Release_ActiveOrConfirmed_RestocksExactlyOnce(bool confirmFirst)
    {
        var reservation = await ReserveAsync();
        if (confirmFirst)
        {
            await _service.ConfirmAsync(reservation.Id);
        }

        (await _service.ReleaseAsync(reservation.Id)).Should().Be(ReleaseResult.Success);
        (await _service.ReleaseAsync(reservation.Id)).Should().Be(ReleaseResult.AlreadyReleased);

        await AssertStateAsync(reservation, ReservationStatus.Released, InitialStock);
    }

    [Fact]
    public async Task Release_AfterExpiry_IsANoOpAndStaysExpired()
    {
        var reservation = await ReserveAsync();
        _clock.Advance(PastExpiry);

        (await _service.ReleaseAsync(reservation.Id)).Should().Be(ReleaseResult.AlreadyReleased);

        await AssertStateAsync(reservation, ReservationStatus.Expired, InitialStock);
    }

    [Fact]
    public async Task UnknownReservation_IsReportedAsNotFound()
    {
        var unknown = Guid.NewGuid();

        (await _service.GetReservationAsync(unknown)).Should().BeNull();
        (await _service.ConfirmAsync(unknown)).Should().Be(ConfirmResult.NotFound);
        (await _service.ReleaseAsync(unknown)).Should().Be(ReleaseResult.NotFound);
    }

    [Fact]
    public async Task ReturnedObjects_AreCopiesOfStoredState()
    {
        var reservation = await ReserveAsync();

        reservation.Status = ReservationStatus.Released;
        (await _service.GetProductAsync(reservation.ProductId))!.Stock = 999;

        await AssertStateAsync(reservation, ReservationStatus.Active, InitialStock - Quantity,
            expectedFrom: reservation.Id);
    }

    [Theory]
    [InlineData(0, TtlSeconds)]
    [InlineData(-1, TtlSeconds)]
    [InlineData(1, 0)]
    public async Task Reserve_WithNonPositiveArguments_Throws(int quantity, int ttlSeconds)
    {
        var product = await _service.CreateProductAsync("Widget", InitialStock);

        var act = () => _service.TryReserveAsync(product.Id, quantity, ttlSeconds);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        (await _service.GetProductAsync(product.Id))!.Stock.Should().Be(InitialStock);
    }

    [Fact]
    public async Task CancelledCall_LeavesStateUntouched()
    {
        var product = await _service.CreateProductAsync("Widget", InitialStock);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var act = () => _service.TryReserveAsync(product.Id, 1, TtlSeconds, cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await _service.GetProductAsync(product.Id))!.Stock.Should().Be(InitialStock);
    }

    private async Task<Reservation> ReserveAsync()
    {
        var product = await _service.CreateProductAsync("Widget", InitialStock);
        var (result, reservation) = await _service.TryReserveAsync(product.Id, Quantity, TtlSeconds);
        result.Should().Be(ReserveResult.Success);
        return reservation!;
    }

    private async Task<int> StockAsync(Reservation reservation) =>
        (await _service.GetProductAsync(reservation.ProductId))!.Stock;

    private async Task AssertStateAsync(
        Reservation reservation, ReservationStatus expectedStatus, int expectedStock, Guid? expectedFrom = null)
    {
        var stored = await _service.GetReservationAsync(expectedFrom ?? reservation.Id);

        stored!.Status.Should().Be(expectedStatus);
        (await StockAsync(reservation)).Should().Be(expectedStock);
    }
}
