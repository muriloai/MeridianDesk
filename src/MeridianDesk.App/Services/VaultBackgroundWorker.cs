using MeridianDesk.Infrastructure.Alerts;
using MeridianDesk.Infrastructure.Google;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MeridianDesk.App.Services;

public sealed class VaultBackgroundWorker(
    IVaultSession vaultSession,
    AlertEngineService alertEngine,
    GoogleSyncOrchestrator googleSync,
    ILogger<VaultBackgroundWorker> logger) : BackgroundService
{
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);

    public void TriggerImmediateRun()
    {
        if (_wakeSignal.CurrentCount == 0)
        {
            _wakeSignal.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (vaultSession.IsVaultOpened && vaultSession.HasUnlockedOnce)
                {
                    await alertEngine.ReconcileAndDeliverAsync(deliverExternal: true, stoppingToken);
                    await googleSync.SyncAllAccountsAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Erro no ciclo em segundo plano.");
            }

            try
            {
                await _wakeSignal.WaitAsync(TimeSpan.FromMinutes(15), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
