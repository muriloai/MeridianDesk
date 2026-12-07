using MeridianDesk.Core.Sync;

namespace MeridianDesk.Integrations.Google;

/// <summary>
/// Maps provider-agnostic domain flags to Google OAuth 2.0 scope URIs.
/// </summary>
public static class GoogleScopeCatalog
{
    public const string Contacts = "https://www.googleapis.com/auth/contacts";
    public const string Calendar = "https://www.googleapis.com/auth/calendar";
    public const string Tasks = "https://www.googleapis.com/auth/tasks";
    public const string DriveAppData = "https://www.googleapis.com/auth/drive.appdata";

    public static IReadOnlyList<string> BuildRequestedScopes(AccountConnectionRequest request)
    {
        var scopes = new List<string> { "openid", "email", "profile" };
        if (request.SyncContacts)
            scopes.Add(Contacts);
        if (request.SyncCalendar)
            scopes.Add(Calendar);
        if (request.SyncTasks)
            scopes.Add(Tasks);
        if (request.EnablePrivateVaultBackup)
            scopes.Add(DriveAppData);
        return scopes;
    }
}
