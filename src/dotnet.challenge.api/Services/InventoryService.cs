using dotnet.challenge.data.Cache;
using dotnet.challenge.data.Entities;

namespace dotnet.challenge.api.Services;

/// <summary>
/// Must be a singleton: the per-product locks that prevent overselling live in this instance.
/// Expiry is also applied on access, because relying on the sweep alone would let reads return stale state.
/// </summary>
public class InventoryService : IInventoryService
{
    private readonly ISimpleObjectCache<Guid, Product> _products;
    private readonly ISimpleObjectCache<Guid, Reservation> _reservations;
    private readonly TimeProvider _timeProvider;
    private readonly KeyedAsyncLock _productLocks = new();

    public InventoryService(
        ISimpleObjectCache<Guid, Product> products,
        ISimpleObjectCache<Guid, Reservation> reservations,
        TimeProvider? timeProvider = null)
    {
        _products = products;
        _reservations = reservations;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    private DateTime UtcNow => _timeProvider.GetUtcNow().UtcDateTime;

    public async Task<Product> CreateProductAsync(
        string name, int stock, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(stock);
        cancellationToken.ThrowIfCancellationRequested();

        var product = new Product
        {
            Id = Guid.NewGuid(),
            Name = name,
            Stock = stock
        };
        await _products.AddAsync(product.Id, product);
        return product.Clone();
    }

    public Task<Product?> GetProductAsync(Guid id, CancellationToken cancellationToken = default) =>
        WithProductLockAsync<Product?>(
            id,
            whenMissing: null,
            async product =>
            {
                await ExpireDueReservationsAsync(product);
                return product.Clone();
            },
            cancellationToken);

    public Task<(ReserveResult Result, Reservation? Reservation)> TryReserveAsync(
        Guid productId, int quantity, int ttlSeconds, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(quantity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(ttlSeconds, 1);

        return WithProductLockAsync<(ReserveResult, Reservation?)>(
            productId,
            whenMissing: (ReserveResult.ProductNotFound, null),
            async product =>
            {
                // Only pay for the expiry scan when the stock on hand is not enough.
                if (product.Stock < quantity)
                {
                    await ExpireDueReservationsAsync(product);
                }

                if (product.Stock < quantity)
                {
                    return (ReserveResult.InsufficientStock, null);
                }

                var now = UtcNow;
                var reservation = new Reservation
                {
                    Id = Guid.NewGuid(),
                    ProductId = productId,
                    Quantity = quantity,
                    CreatedAt = now,
                    ExpiresAt = now.AddSeconds(ttlSeconds),
                    Status = ReservationStatus.Active
                };

                product.Stock -= quantity;
                await _products.UpdateAsync(productId, product);
                await _reservations.AddAsync(reservation.Id, reservation);

                return (ReserveResult.Success, reservation.Clone());
            },
            cancellationToken);
    }

    public Task<Reservation?> GetReservationAsync(Guid id, CancellationToken cancellationToken = default) =>
        WithReservationLockAsync<Reservation?>(
            id,
            whenMissing: null,
            (reservation, _) => Task.FromResult<Reservation?>(reservation.Clone()),
            cancellationToken);

    public Task<ConfirmResult> ConfirmAsync(Guid reservationId, CancellationToken cancellationToken = default) =>
        WithReservationLockAsync(
            reservationId,
            whenMissing: ConfirmResult.NotFound,
            async (reservation, _) =>
            {
                switch (reservation.Status)
                {
                    case ReservationStatus.Active:
                        reservation.Status = ReservationStatus.Confirmed;
                        await _reservations.UpdateAsync(reservation.Id, reservation);
                        return ConfirmResult.Success;

                    case ReservationStatus.Confirmed:
                        return ConfirmResult.AlreadyConfirmed;

                    default:
                        return ConfirmResult.IllegalState;
                }
            },
            cancellationToken);

    public Task<ReleaseResult> ReleaseAsync(Guid reservationId, CancellationToken cancellationToken = default) =>
        WithReservationLockAsync(
            reservationId,
            whenMissing: ReleaseResult.NotFound,
            async (reservation, product) =>
            {
                if (reservation.Status is ReservationStatus.Released or ReservationStatus.Expired)
                {
                    return ReleaseResult.AlreadyReleased;
                }

                await ReturnStockAsync(reservation, product, ReservationStatus.Released);
                return ReleaseResult.Success;
            },
            cancellationToken);

    public async Task SweepExpiredAsync(CancellationToken cancellationToken = default)
    {
        var now = UtcNow;

        // Unlocked pre-filter; each candidate is re-checked under its product's lock.
        var candidatesByProduct = (await _reservations.GetAllAsync())
            .Where(r => r.Status == ReservationStatus.Active && IsExpired(r, now))
            .GroupBy(r => r.ProductId)
            .ToList();

        foreach (var candidates in candidatesByProduct)
        {
            await WithProductLockAsync(
                candidates.Key,
                whenMissing: false,
                async product =>
                {
                    foreach (var candidate in candidates)
                    {
                        var reservation = await _reservations.GetAsync(candidate.Id);
                        if (reservation is not null)
                        {
                            await ExpireIfDueAsync(reservation, product);
                        }
                    }

                    return true;
                },
                cancellationToken);
        }
    }


    // Kept for compatibility with the scaffold's public signature. It reads the system clock,
    // so the service itself uses the overload that takes the time from the injected provider.
    /// <summary> True if the reservation's expiry has passed. </summary>
    public static bool IsExpired(Reservation reservation) =>
        IsExpired(reservation, DateTime.UtcNow);

    public static bool IsExpired(Reservation reservation, DateTime utcNow)
    {
        return reservation.ExpiresAt < utcNow;
    }

    // Cancellation is honoured only while waiting for the lock, so a change is never left halfway.
    private async Task<TResult> WithProductLockAsync<TResult>(
        Guid productId,
        TResult whenMissing,
        Func<Product, Task<TResult>> action,
        CancellationToken cancellationToken)
    {
        // Checked first so that unknown ids never allocate a lock. Products are never deleted.
        if (await _products.GetAsync(productId) is null)
        {
            return whenMissing;
        }

        using var productLock = await _productLocks.AcquireAsync(productId, cancellationToken);

        // Read again: what was seen before holding the lock may be stale.
        var product = await _products.GetAsync(productId);
        return product is null ? whenMissing : await action(product);
    }

    private async Task<TResult> WithReservationLockAsync<TResult>(
        Guid reservationId,
        TResult whenMissing,
        Func<Reservation, Product, Task<TResult>> action,
        CancellationToken cancellationToken)
    {
        // Only used to find the owning product; ProductId never changes.
        var found = await _reservations.GetAsync(reservationId);
        if (found is null)
        {
            return whenMissing;
        }

        return await WithProductLockAsync(
            found.ProductId,
            whenMissing,
            async product =>
            {
                var reservation = await _reservations.GetAsync(reservationId);
                if (reservation is null)
                {
                    return whenMissing;
                }

                await ExpireIfDueAsync(reservation, product);
                return await action(reservation, product);
            },
            cancellationToken);
    }

    /// <summary>Caller must hold the product's lock.</summary>
    private async Task ExpireDueReservationsAsync(Product product)
    {
        // Linear in the total number of reservations, which is acceptable for an in-memory store.
        var reservations = await _reservations.GetAllAsync();
        foreach (var reservation in reservations.Where(r => r.ProductId == product.Id))
        {
            await ExpireIfDueAsync(reservation, product);
        }
    }

    /// <summary>Caller must hold the product's lock.</summary>
    private async Task ExpireIfDueAsync(Reservation reservation, Product product)
    {
        if (reservation.Status == ReservationStatus.Active && IsExpired(reservation, UtcNow))
        {
            await ReturnStockAsync(reservation, product, ReservationStatus.Expired);
        }
    }

    /// <summary>Caller must hold the product's lock and have checked that the stock is still held.</summary>
    private async Task ReturnStockAsync(Reservation reservation, Product product, ReservationStatus newStatus)
    {
        reservation.Status = newStatus;
        product.Stock += reservation.Quantity;

        await _reservations.UpdateAsync(reservation.Id, reservation);
        await _products.UpdateAsync(product.Id, product);
    }
}
