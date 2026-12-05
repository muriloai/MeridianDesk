using MeridianDesk.Core.Ports;
using Microsoft.Extensions.DependencyInjection;

namespace MeridianDesk.Integrations.Google;

/// <summary>
/// Registers all Google OAuth, REST sync, encrypted Drive backup, and record transfer adapters.
/// </summary>
public static class GoogleIntegrationServiceCollectionExtensions
{
    public static IServiceCollection AddGoogleIntegration(
        this IServiceCollection services,
        string? defaultClientId = null,
        string? defaultClientSecret = null)
    {
        services.AddSingleton(new GoogleOAuthClientOptions(
            defaultClientId ?? Environment.GetEnvironmentVariable("MERIDIAN_GOOGLE_CLIENT_ID") ?? string.Empty,
            defaultClientSecret ?? Environment.GetEnvironmentVariable("MERIDIAN_GOOGLE_CLIENT_SECRET")));

        services.AddSingleton<IGoogleAuthPort, GoogleOAuthDesktopAdapter>();
        services.AddSingleton<GoogleRestSyncAdapter>();
        services.AddSingleton<IGoogleSyncPort>(sp => sp.GetRequiredService<GoogleRestSyncAdapter>());
        services.AddSingleton<IGooglePrivateVaultDrivePort>(sp => sp.GetRequiredService<GoogleRestSyncAdapter>());

        services.AddSingleton<GoogleOAuthProfileService>();
        services.AddSingleton<IOAuthProfileService>(sp => sp.GetRequiredService<GoogleOAuthProfileService>());

        services.AddSingleton<GooglePrivateVaultSyncService>();
        services.AddSingleton<IGooglePrivateVaultTransferPort>(sp => sp.GetRequiredService<GooglePrivateVaultSyncService>());
        services.AddSingleton<IPrivateVaultPendingTracker>(sp => sp.GetRequiredService<GooglePrivateVaultSyncService>());

        services.AddSingleton<GoogleAccountAccessTokenProvider>();
        services.AddSingleton<IGoogleRecordTransferPort, GoogleRecordTransferPort>();

        services.AddSingleton<GoogleRecordTransferService>();
        services.AddSingleton<IRecordTransferService>(sp => sp.GetRequiredService<GoogleRecordTransferService>());

        services.AddSingleton<GoogleSyncOrchestrator>();
        services.AddSingleton<IAccountProviderIntegration>(sp => sp.GetRequiredService<GoogleSyncOrchestrator>());

        return services;
    }
}
