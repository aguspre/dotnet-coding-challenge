# Submission — Inventory Reservations (.NET Coding Challenge)

## 1. The Five Scaffold Defects (One Sentence Each)

1. **`SimpleObjectCache.cs`**: The singleton cache used a non-thread-safe `Dictionary`, so concurrent writes corrupted it; `ConcurrentDictionary` with an atomic `TryUpdate` loop makes each cache operation safe.
2. **`InventoryService.TryReserveAsync`**: Stock was checked and decremented without synchronisation, allowing overselling; a per-product async lock now makes check, decrement and save one atomic step without blocking other products.
3. **`ReservationsController.CreateReservation`**: Insufficient stock returned `200 OK`, so a rejection looked like success; it now returns `409 Conflict`, as the specification requires.
4. **`InventoryService.IsExpired`**: A UTC `ExpiresAt` was compared with local `DateTime.Now`, shifting expiry by the host's UTC offset; creation and expiry now use the same UTC `TimeProvider` clock, so the time zone is irrelevant.
5. **`ReservationExpirySweeper.cs`**: A fire-and-forget loop blocked a thread, used sync-over-async and ignored shutdown; a `BackgroundService` awaiting a `PeriodicTimer` with the stopping token blocks nothing and stops cleanly with the host.

---

## 2. Architectural & Design Decisions

### Concurrency
- I use one lock per product, so requests for different products don't wait on each other. It's a `SemaphoreSlim` because I can't `await` inside a `lock` block.
- Each operation takes only one lock at a time, so they can't deadlock.
- A request can be cancelled while it waits for the lock, but not halfway through a change, so stock and reservations stay in sync.
- The service returns copies, so nobody outside can change what is stored.
- I didn't add a separate index of reservations: I read them from the cache, so there is only one place to keep up to date.
- The cache lists items without locking the dictionary. Using `Values` locked all of it, so reading one busy product slowed down the others. The trade-off is that listing is a bit slower and isn't an exact snapshot, which is fine because a product's reservations are only added under its lock.

### Expiry and states
- The background sweeper alone could leave a `GET` showing old data for up to a second, so I also expire overdue reservations when they are read or used.
- Releasing a `Confirmed` reservation is allowed and returns the stock. The README doesn't cover this case, so I followed the `TODO` in the scaffold.

### API
- I kept `DELETE` for release because the README asks for it. A `POST /{id}/release` would also make sense, since the reservation isn't actually deleted.
- All errors use `ProblemDetails`, the same format ASP.NET Core already uses for `400`. That includes unknown routes and unexpected exceptions, using the built-in middleware.
- A missing or empty `productId`, or a missing `stock`, now returns `400`. Before, they were treated as default values.
- Numbers sent as text (like `"stock": "5"`) also return `400`.
- `status` is returned as text (`"Active"`, `"Confirmed"`, etc.) instead of a number.

### Background sweeper
- It gets the service injected directly, since both are singletons and no scope is needed.
- If one sweep fails, it logs the error and keeps running. It stops cleanly when the app shuts down.

---

## 3. Testing Note and Known Limitations

- After I fixed only the cache, `ConcurrencyTests` passed in one run even though overselling was still possible. I added `InventoryConcurrencyTests`, which simulates a slow cache: it made 50 reservations on a stock of 10 until I added the lock.
- The locks live in memory, so this only works with a single instance. With several instances, the store would have to handle concurrency.
- To find expired reservations I go through all of them, and old ones are never deleted. That's fine here, but it wouldn't scale.

---

## 4. NuGet Packages Added (Ground Rule #5)

I didn't add any packages to the app itself, only two official Microsoft ones to the test project:

- `Microsoft.AspNetCore.Mvc.Testing` (`8.0.10`): to test the API over HTTP in memory, including status codes, validation, headers and JSON.
- `Microsoft.Extensions.TimeProvider.Testing` (`8.10.0`): to control the clock, so I can test expiry without waiting for real time to pass.
