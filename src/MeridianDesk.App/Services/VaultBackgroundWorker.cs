using MeridianDesk.Core.Common;
using MeridianDesk.Infrastructure.Alerts;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MeridianDesk.App.Services;

public sealed class VaultBackgroundWorker(
    IVaultSession vaultSession,
    AlertEngineService alertEngine,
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
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                AppDiagnosticLog.Default.RecordException("BackgroundWorker", "AlertReconcileCycle", ex);
#if DEBUG
                logger.LogWarning(ex, "Background alert cycle failed.");
#else
                logger.LogWarning("Background alert cycle failed ({ExceptionType}).", ex.GetType().Name);
#endif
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
