using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;

namespace MeridianDesk.App.ViewModels;

public sealed record VaultDiscoveryDisplayItem(VaultBackupDiscoveryItem Item, bool IsPinned, bool IsSelectedPrincipal)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Item.DisplayName) ? Item.FileName : Item.DisplayName;
    public string FilePath => Item.FilePath;
    public string VaultIdText => Item.VaultId?.ToString("D") ?? "—";
    public string TypeText => Item.IsBackupFile ? Strings.Gate_DiscoveredKindBackup : Strings.Gate_DiscoveredKindMain;
    public string LastDataWriteText => Item.LastDataWriteAtUtc is { } time
        ? Strings.Format(Strings.Gate_DiscoveredDataWrittenFormat, time.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", System.Globalization.CultureInfo.InvariantCulture))
        : Strings.Format(Strings.Gate_DiscoveredDataWrittenFormat, "—");

    public string MetadataText => Strings.Format(
        Strings.Gate_DiscoveredVaultDetailsFormat,
        Item.RecognizableVaultId,
        string.IsNullOrWhiteSpace(Item.SeriesLabel) ? "—" : Item.SeriesLabel,
        Item.ContainerFormatVersion?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "—",
        Item.SchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
        string.IsNullOrWhiteSpace(Item.MinAppVersion) ? "—" : Item.MinAppVersion);

    public string CompatibilityText => Item.InspectionStatus switch
    {
        VaultInspectionStatus.ValidCompatible => Strings.Gate_CompatibilityCompatible,
        VaultInspectionStatus.NeedsUpgrade => Strings.Gate_CompatibilityNeedsUpgrade,
        VaultInspectionStatus.NewerThanApp => Strings.Gate_CompatibilityNewer,
        VaultInspectionStatus.CorruptedHeader => Strings.Gate_CompatibilityCorrupted,
        _ => Strings.Gate_CompatibilityUnknown
    };

    public string ComparisonText => !string.IsNullOrWhiteSpace(Item.ComparisonSummary)
        ? Item.ComparisonSummary
        : Item.IsBackupFile
            ? Strings.Gate_CompareNotAvailable
            : string.Empty;

    public string PinActionText => IsPinned ? Strings.Gate_UnpinButton : Strings.Gate_PinButton;
    public string SelectActionText => IsSelectedPrincipal ? Strings.Gate_SelectedPrincipal : Strings.Gate_SelectVaultButton;
    public bool CanSelect => !Item.IsBackupFile && Item.IsValidMeridianFile && !IsSelectedPrincipal;
}

public sealed record PinnedVaultDisplayItem(
    VaultSelectionReference Reference,
    string DisplayName,
    string StatusText,
    bool IsAvailable,
    bool HasIdentityMismatch)
{
    public string FilePath => Reference.FilePath;
    public string VaultIdText => Reference.ExpectedVaultId.ToString("D");
}
