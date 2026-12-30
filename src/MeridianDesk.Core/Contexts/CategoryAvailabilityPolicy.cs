using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Settings;

namespace MeridianDesk.Core.Contexts;

public interface ISyncExcludableRecord
{
    bool ExcludeFromGoogleSync { get; set; }
}

public enum AppDomainCategory
{
    Contacts = 0,
    Calendar = 1,
    Tasks = 2,
    Notes = 3,
    Finance = 4,
    Subscriptions = 5,
    Focus = 6
}

public enum CategoryAccessMode
{
    NotManaged = 0,
    LocalOnly = 1,
    SyncEnabled = 2
}

/// <summary>
/// Single source of truth for per-owner, per-category availability and cloud sync eligibility.
/// </summary>
public static class CategoryAvailabilityPolicy
{
    public static CategoryAccessMode ResolveAccess(
        OwnerContext owner,
        ConnectedAccount? account,
        VaultSettings settings,
        AppDomainCategory category)
    {
        if (owner.Kind == OwnerContextKind.Local)
            return settings.AllowLocalContext ? CategoryAccessMode.LocalOnly : CategoryAccessMode.NotManaged;

        if (account is null)
            return CategoryAccessMode.NotManaged;

        var isAccountAuthorized = account.Status != AccountStatus.Revoked;

        return category switch
        {
            AppDomainCategory.Contacts => !account.EnableContactsSync ? CategoryAccessMode.NotManaged : (isAccountAuthorized ? CategoryAccessMode.SyncEnabled : CategoryAccessMode.LocalOnly),
            AppDomainCategory.Calendar => !account.EnableCalendarSync ? CategoryAccessMode.NotManaged : (isAccountAuthorized ? CategoryAccessMode.SyncEnabled : CategoryAccessMode.LocalOnly),
            AppDomainCategory.Tasks => !account.EnableTasksSync ? CategoryAccessMode.NotManaged : (isAccountAuthorized ? CategoryAccessMode.SyncEnabled : CategoryAccessMode.LocalOnly),
            AppDomainCategory.Notes => ResolvePrivateCategory(account, account.EnableNotesBackup, isAccountAuthorized),
            AppDomainCategory.Finance => ResolvePrivateCategory(account, account.EnableFinanceBackup, isAccountAuthorized),
            AppDomainCategory.Subscriptions => ResolvePrivateCategory(account, account.EnableSubscriptionsBackup, isAccountAuthorized),
            AppDomainCategory.Focus => ResolvePrivateCategory(account, account.EnableFocusTimeBackup, isAccountAuthorized),
            _ => CategoryAccessMode.NotManaged
        };
    }

    public static bool CanManage(CategoryAccessMode mode) => mode != CategoryAccessMode.NotManaged;

    public static bool ShouldSyncRecord(CategoryAccessMode mode, bool excludeFromGoogleSync) =>
        mode == CategoryAccessMode.SyncEnabled && !excludeFromGoogleSync;

    private static CategoryAccessMode ResolvePrivateCategory(ConnectedAccount account, bool categorySyncEnabled, bool isAccountAuthorized)
    {
        var hasDrivePermission = isAccountAuthorized &&
            account.EnableMeridianDataBackup &&
            categorySyncEnabled &&
            account.GrantedScopes.Contains("drive.appdata", StringComparison.OrdinalIgnoreCase);
        return hasDrivePermission ? CategoryAccessMode.SyncEnabled : CategoryAccessMode.LocalOnly;
    }
}
