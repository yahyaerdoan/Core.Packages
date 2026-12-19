using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Core.CrossCuttingConcernLayer.BackgroundJobs;

/// <summary>
/// Runs <see cref="RunOnceAsync"/> at start-up and then every <see cref="Interval"/>.
/// A failed or timed-out run is logged and the next one still happens; only stopping the host ends the loop.
/// </summary>
public abstract partial class PeriodicBackgroundService(ILogger logger, TimeProvider timeProvider) : BackgroundService
{
    /// <summary>The derived service's logger, so a run can log with the service's own category.</summary>
    protected ILogger Logger { get; } = logger;

    /// <summary>The clock both the interval and the runs use.</summary>
    protected TimeProvider TimeProvider { get; } = timeProvider;

    /// <summary>Time between the start of one run and the next.</summary>
    protected abstract TimeSpan Interval { get; }

    /// <summary>False keeps the service from running at all, for example when turned off in configuration.</summary>
    protected virtual bool IsEnabled => true;

    /// <summary>One pass of the job.</summary>
    protected abstract Task RunOnceAsync(CancellationToken cancellationToken);

    protected sealed override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!IsEnabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(Interval, TimeProvider);

        do
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            // A cancellation the host did not ask for (a provider timeout) is a failed run, not a stop.
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                LogRunFailed(Logger, ex, GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "{Service} run failed unexpectedly.")]
    private static partial void LogRunFailed(ILogger logger, Exception exception, string service);
}
