using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace TFM.Nucleus.Data.Settings;

/// <summary>
/// Loads the settings when the host starts, if the host has not already, and then refreshes the
/// snapshot every <see cref="NucleusSettingsOptions.RefreshInterval"/>. It is the only thing that
/// reads the database between saves.
/// </summary>
internal sealed class SettingsRefreshService(
    SettingsManager manager,
    IOptions<NucleusSettingsOptions> options,
    TimeProvider time,
    ILogger<SettingsRefreshService> logger) : BackgroundService
{
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await manager.LoadAtStartupAsync(cancellationToken).ConfigureAwait(false);
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        TimeSpan interval = options.Value.RefreshInterval;
        if (interval <= TimeSpan.Zero)
            return;

        using PeriodicTimer timer = new(interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    if (await manager.ReloadAsync(stoppingToken).ConfigureAwait(false))
                        logger.LogInformation("The stored settings changed and were reloaded.");
                }
                catch (SettingsException ex)
                {
                    // The snapshot in hand stays; the next tick tries again.
                    logger.LogWarning(ex, "The stored settings could not be refreshed; keeping the values already loaded.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
