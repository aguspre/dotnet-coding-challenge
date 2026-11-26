using dotnet.challenge.api.Services;

namespace dotnet.challenge.api.Background;

/// <summary>
/// Periodically sweeps Active reservations whose ExpiresAt has passed and returns
/// their quantity to the owning product's Stock.
/// </summary>
public class ReservationExpirySweeper : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    private readonly IInventoryService _inventory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ReservationExpirySweeper> _logger;

    public ReservationExpirySweeper(
        IInventoryService inventory,
        TimeProvider timeProvider,
        ILogger<ReservationExpirySweeper> logger)
    {
        _inventory = inventory;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, _timeProvider);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await _inventory.SweepExpiredAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // One failed sweep must not end the loop (or, by default, stop the host).
                    _logger.LogError(ex, "Expiry sweep failed");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful shutdown requested.
        }
    }
}
