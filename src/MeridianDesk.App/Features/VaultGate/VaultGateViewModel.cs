using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Vault;

namespace MeridianDesk.App.ViewModels;

public enum PinnedVaultReassociationResult
{
    Failed = 0,
    NeedsIdentityConfirmation = 1,
    Reassociated = 2
}

/// <summary>
/// Strictly public pre-login ViewModel. Has zero dependencies on unlocked vault sessions,
/// database contexts, OAuth credentials, or restricted workspace settings.
/// </summary>
public sealed partial class VaultGateViewModel : ObservableObject
{
    private readonly IVaultGateFacade _gateFacade;
    private readonly IAppDeploymentEnvironment? _deployment;
    private readonly IVaultSelectionPreferences? _vaultSelectionPreferences;

    public event EventHandler? LanguageChanged;
    public event EventHandler? VaultUnlocked;

    public VaultGateViewModel(
        IVaultGateFacade gateFacade,
        IAppDeploymentEnvironment? deployment = null,
        IVaultSelectionPreferences? vaultSelectionPreferences = null)
    {
        _gateFacade = gateFacade;
        _deployment = deployment;
        _vaultSelectionPreferences = vaultSelectionPreferences;

        var initialCulture = Strings.Culture?.Name ?? "en";
        _selectedLanguageCode = initialCulture.StartsWith("pt", StringComparison.OrdinalIgnoreCase) ? "pt-BR" : "en";
        _selectedCurrencyCode = DomainPrimitives.ActiveCurrencyCode;
        _selectedCountry = CountryCallingCodeCatalog.FindByDialCode(PhoneNormalizer.ActiveDefaultCountryCallingCode);
        foreach (var country in CountryCallingCodeCatalog.All)
            FilteredCountries.Add(country);

        RefreshPathDisplay();
        ApplyHeaderPreferencesFromInspection(_gateFacade.InspectCurrent(), raiseLanguageEvent: false);
        RefreshDeploymentState();
        RefreshPinnedVaults();
    }

    [ObservableProperty] private string _selectedLanguageCode;
    [ObservableProperty] private bool _hasUserOverriddenLanguage;
    [ObservableProperty] private string _selectedCurrencyCode = DomainPrimitives.DefaultCurrencyCode;
    [ObservableProperty] private bool _hasUserOverriddenCurrency;
    [ObservableProperty] private string _countrySearchText = string.Empty;
    [ObservableProperty] private CountryCallingCode _selectedCountry;
    [ObservableProperty] private bool _hasUserOverriddenCountry;
    [ObservableProperty] private bool _vaultExists;
    [ObservableProperty] private bool _isCreatingNewVault;
    [ObservableProperty] private string _vaultDirectoryDisplay = string.Empty;
    [ObservableProperty] private string _vaultFolderName = Strings.Common_DefaultVaultName;
    [ObservableProperty] private string _vaultDisplayName = Strings.Common_DefaultVaultName;
    [ObservableProperty] private string _vaultNameInput = VaultPaths.DefaultVaultBaseName;
    [ObservableProperty] private bool _hasSelectedVaultIdentityConflict;
    [ObservableProperty] private string? _selectedVaultIdentityConflictText;
    [ObservableProperty] private bool _hasSelectedVaultPathProblem;
    [ObservableProperty] private string? _selectedVaultPathProblemText;

    public bool HasSelectedVaultSelectionWarning => HasSelectedVaultIdentityConflict || HasSelectedVaultPathProblem;
    public bool CanConfirmSelectedVaultIdentityChange => HasSelectedVaultIdentityConflict;
    public string? SelectedVaultSelectionWarningText => HasSelectedVaultIdentityConflict
        ? SelectedVaultIdentityConflictText
        : SelectedVaultPathProblemText;

    partial void OnHasSelectedVaultIdentityConflictChanged(bool value) => NotifySelectionWarningChanged();
    partial void OnSelectedVaultIdentityConflictTextChanged(string? value) => NotifySelectionWarningChanged();
    partial void OnHasSelectedVaultPathProblemChanged(bool value) => NotifySelectionWarningChanged();
    partial void OnSelectedVaultPathProblemTextChanged(string? value) => NotifySelectionWarningChanged();

    private void NotifySelectionWarningChanged()
    {
        OnPropertyChanged(nameof(HasSelectedVaultSelectionWarning));
        OnPropertyChanged(nameof(CanConfirmSelectedVaultIdentityChange));
        OnPropertyChanged(nameof(SelectedVaultSelectionWarningText));
        OnPropertyChanged(nameof(CanCompareSelectedBackup));
    }

    // Discreet Public Settings & Comparative Restore View
    [ObservableProperty] private bool _isPublicSettingsOpen;
    [ObservableProperty] private bool _isRestoreBackupViewOpen;
    [ObservableProperty] private VaultDiscoveryDisplayItem? _selectedBackupItem;
    [ObservableProperty] private string? _restoreStatusMessage;
    [ObservableProperty] private bool _isVaultRecordComparisonOpen;
    [ObservableProperty] private bool _isComparingVaultRecords;
    [ObservableProperty] private string? _vaultRecordComparisonStatusMessage;
    [ObservableProperty] private string? _vaultRecordComparisonSummary;
    [ObservableProperty] private VaultRecordComparisonReport? _lastVaultRecordComparison;

    private Guid? _observedPrincipalVaultId;
    private string? _observedPrincipalFilePath;
    private string _observedPrincipalDisplayName = string.Empty;
    private bool _observedPrincipalIsCompatible;
    private CancellationTokenSource? _comparisonCts;
    private long _comparisonGeneration;

    public bool CanCompareSelectedBackup =>
        !IsComparingVaultRecords &&
        !HasSelectedVaultIdentityConflict &&
        _observedPrincipalIsCompatible &&
        _observedPrincipalVaultId is { } principalId &&
        principalId != Guid.Empty &&
        SelectedBackupItem?.Item.IsCompatibleWithCurrentApp == true &&
        SelectedBackupItem?.Item.ComparisonKind == VaultBackupComparisonKind.DifferentLineage &&
        SelectedBackupItem.Item.VaultId is { } sourceId &&
        sourceId != Guid.Empty &&
        sourceId != principalId;

    public string? VaultRecordComparisonTargetsText
    {
        get
        {
            if (LastVaultRecordComparison is { } report)
            {
                return Strings.Format(
                    Strings.Gate_CompareTargetsFormat,
                    string.IsNullOrWhiteSpace(report.PrincipalDisplayName) ? _observedPrincipalDisplayName : report.PrincipalDisplayName,
                    report.PrincipalVaultId.ToString("N")[..8],
                    string.IsNullOrWhiteSpace(report.PrincipalFilePath) ? _gateFacade.CurrentPaths.VaultFilePath : report.PrincipalFilePath,
                    string.IsNullOrWhiteSpace(report.SourceDisplayName) ? (SelectedBackupItem?.DisplayName ?? string.Empty) : report.SourceDisplayName,
                    report.SourceVaultId.ToString("N")[..8],
                    string.IsNullOrWhiteSpace(report.SourceFilePath) ? (SelectedBackupItem?.FilePath ?? string.Empty) : report.SourceFilePath);
            }

            if (_observedPrincipalVaultId is not { } principalId ||
                SelectedBackupItem is not { Item.VaultId: { } sourceId } selected)
                return null;

            return Strings.Format(
                Strings.Gate_CompareTargetsFormat,
                _observedPrincipalDisplayName,
                principalId.ToString("N")[..8],
                _observedPrincipalFilePath ?? _gateFacade.CurrentPaths.VaultFilePath,
                selected.DisplayName,
                sourceId.ToString("N")[..8],
                selected.FilePath);
        }
    }

    partial void OnSelectedBackupItemChanged(VaultDiscoveryDisplayItem? value)
    {
        OnPropertyChanged(nameof(CanCompareSelectedBackup));
        OnPropertyChanged(nameof(VaultRecordComparisonTargetsText));
    }

    partial void OnIsComparingVaultRecordsChanged(bool value) =>
        OnPropertyChanged(nameof(CanCompareSelectedBackup));

    partial void OnLastVaultRecordComparisonChanged(VaultRecordComparisonReport? value) =>
        OnPropertyChanged(nameof(VaultRecordComparisonTargetsText));

    // Adobe Premiere Style Upgrade Flow
    [ObservableProperty] private bool _isPremiereUpgradeOpen;
    [ObservableProperty] private string _premiereSourceVaultPath = string.Empty;
    [ObservableProperty] private string _premiereFromSeries = string.Empty;
    [ObservableProperty] private string _premiereToSeries = string.Empty;
    [ObservableProperty] private string _premiereBackupFileName = string.Empty;
    [ObservableProperty] private string _premiereBodyText = string.Empty;
    [ObservableProperty] private string _premiereProgressText = string.Empty;
    [ObservableProperty] private bool _isUpgradingVault;
    [ObservableProperty] private bool _isPromotionCollisionOpen;
    [ObservableProperty] private VaultUpgradeCollisionPreview? _promotionCollisionPreview;
    [ObservableProperty] private string? _gateStatusMessage;
    [ObservableProperty] private string? _promotionCollisionStatusText;

    private VaultPromotionConfirmation? _promotionConfirmation;

    // Deployment Mode
    [ObservableProperty] private bool _isInstalledMode;
    [ObservableProperty] private bool _hasKnownDeploymentMode;
    [ObservableProperty] private bool _isZeroResidueMode;
    [ObservableProperty] private string _deploymentModeLabel = string.Empty;

    public IReadOnlyList<CurrencyOption> AvailableCurrencies => DomainPrimitives.SupportedCurrencies;
    public ObservableCollection<CountryCallingCode> FilteredCountries { get; } = [];
    public string SelectedPhoneCountryCode => SelectedCountry?.DialCode ?? CountryCallingCodeCatalog.DefaultDialCode;

    public ObservableCollection<VaultDiscoveryDisplayItem> DiscoveredMainVaults { get; } = [];
    public ObservableCollection<VaultDiscoveryDisplayItem> DiscoveredBackups { get; } = [];
    public ObservableCollection<PinnedVaultDisplayItem> PinnedVaults { get; } = [];

    public string PromotionCollisionActionText => PromotionCollisionPreview?.DestinationExists == false
        ? Strings.Upgrade_CollisionCreate
        : Strings.Upgrade_CollisionReplace;

    public string PromotionCollisionDestinationStatusText
    {
        get
        {
            if (PromotionCollisionPreview is not { } preview)
                return string.Empty;

            if (!preview.DestinationExists)
                return Strings.Upgrade_CollisionMissingDestination;

            var status = preview.Destination.Status switch
            {
                VaultInspectionStatus.ValidCompatible => Strings.Upgrade_CollisionStatusCompatible,
                VaultInspectionStatus.NeedsUpgrade => Strings.Upgrade_CollisionStatusNeedsUpgrade,
                VaultInspectionStatus.NewerThanApp => Strings.Upgrade_CollisionStatusNewer,
                VaultInspectionStatus.CorruptedHeader => Strings.Upgrade_CollisionStatusCorrupted,
                VaultInspectionStatus.NotFound => Strings.Upgrade_CollisionMissingDestination,
                _ => Strings.Upgrade_CollisionStatusUnknown
            };
            var details = string.IsNullOrWhiteSpace(preview.Destination.ErrorMessage)
                ? string.Empty
                : $" — {preview.Destination.ErrorMessage}";
            return Strings.Format(Strings.Upgrade_CollisionDestinationStatus, status + details);
        }
    }

    partial void OnPromotionCollisionPreviewChanged(VaultUpgradeCollisionPreview? value)
    {
        OnPropertyChanged(nameof(PromotionCollisionActionText));
        OnPropertyChanged(nameof(PromotionCollisionDestinationStatusText));
    }

    partial void OnSelectedCurrencyCodeChanged(string value)
    {
        var normalized = DomainPrimitives.NormalizeCurrencyCode(value);
        DomainPrimitives.SetActiveCurrency(normalized);
        HasUserOverriddenCurrency = true;
    }

    partial void OnCountrySearchTextChanged(string value)
    {
        var matches = CountryCallingCodeCatalog.Search(value);
        FilteredCountries.Clear();
        foreach (var item in matches)
            FilteredCountries.Add(item);

        if (matches.Count > 0 && (SelectedCountry is null || !matches.Contains(SelectedCountry)))
        {
            SelectedCountry = matches[0];
        }
    }

    partial void OnSelectedCountryChanged(CountryCallingCode value)
    {
        if (value is null)
            return;
        PhoneNormalizer.SetDefaultCountryCallingCode(value.DialCode);
        HasUserOverriddenCountry = true;
        OnPropertyChanged(nameof(SelectedPhoneCountryCode));
    }

    public bool IsEnglishSelected => string.Equals(SelectedLanguageCode, "en", StringComparison.OrdinalIgnoreCase);
    public bool IsPortugueseSelected => SelectedLanguageCode.StartsWith("pt", StringComparison.OrdinalIgnoreCase);

    public void RefreshPathDisplay()
    {
        VaultExists = _gateFacade.VaultExists;
        VaultDirectoryDisplay = _gateFacade.CurrentPaths.VaultFilePath;
        VaultFolderName = _gateFacade.CurrentPaths.GetFolderLabel();
        var inspection = _gateFacade.InspectCurrent();
        VaultDisplayName = string.IsNullOrWhiteSpace(inspection.DisplayName)
            ? VaultPaths.ExtractBaseName(inspection.FileName)
            : inspection.DisplayName;
        UpdateObservedPrincipal(inspection);
        RefreshSelectedVaultIdentityConflict(inspection);
        RefreshDeploymentState();
    }

    private void UpdateObservedPrincipal(VaultInspectionResult inspection)
    {
        if (inspection.VaultId is { } id && inspection.Status is
            VaultInspectionStatus.ValidCompatible or VaultInspectionStatus.NeedsUpgrade or VaultInspectionStatus.NewerThanApp)
        {
            _observedPrincipalVaultId = id;
            _observedPrincipalFilePath = Path.GetFullPath(inspection.FilePath);
            _observedPrincipalDisplayName = string.IsNullOrWhiteSpace(inspection.DisplayName)
                ? VaultPaths.ExtractBaseName(inspection.FileName)
                : inspection.DisplayName;
            _observedPrincipalIsCompatible = inspection.Status == VaultInspectionStatus.ValidCompatible;
        }
        else
        {
            _observedPrincipalVaultId = null;
            _observedPrincipalFilePath = null;
            _observedPrincipalDisplayName = string.Empty;
            _observedPrincipalIsCompatible = false;
        }

        OnPropertyChanged(nameof(CanCompareSelectedBackup));
        OnPropertyChanged(nameof(VaultRecordComparisonTargetsText));
    }

    private void RefreshSelectedVaultIdentityConflict(VaultInspectionResult inspection)
    {
        HasSelectedVaultIdentityConflict = TryGetSelectedVaultIdentityConflict(inspection, out var expectedId, out var actualId);
        SelectedVaultIdentityConflictText = HasSelectedVaultIdentityConflict
            ? Strings.Format(
                Strings.Gate_SelectedVaultIdentityChanged,
                expectedId.ToString("N")[..8],
                actualId.ToString("N")[..8])
            : null;

        var selected = _vaultSelectionPreferences?.GetSelectedVault();
        var sameSelectedPath = selected is not null && string.Equals(
            Path.GetFullPath(selected.FilePath),
            Path.GetFullPath(_gateFacade.CurrentPaths.VaultFilePath),
            StringComparison.OrdinalIgnoreCase);
        HasSelectedVaultPathProblem = !HasSelectedVaultIdentityConflict && sameSelectedPath && inspection.Status is
            (VaultInspectionStatus.NotFound or VaultInspectionStatus.NotMeridianVault or VaultInspectionStatus.CorruptedHeader);
        SelectedVaultPathProblemText = HasSelectedVaultPathProblem
            ? Strings.Format(Strings.Gate_SelectedVaultUnavailable, selected!.ExpectedVaultId.ToString("N")[..8])
            : null;
    }

    private bool TryGetSelectedVaultIdentityConflict(
        VaultInspectionResult inspection,
        out Guid expectedId,
        out Guid actualId)
    {
        expectedId = Guid.Empty;
        actualId = Guid.Empty;
        var selected = _vaultSelectionPreferences?.GetSelectedVault();
        if (selected is null || inspection.VaultId is not { } observedId || observedId == selected.ExpectedVaultId ||
            inspection.Status is VaultInspectionStatus.NotFound or VaultInspectionStatus.NotMeridianVault or VaultInspectionStatus.CorruptedHeader)
            return false;

        if (!string.Equals(
                Path.GetFullPath(selected.FilePath),
                Path.GetFullPath(_gateFacade.CurrentPaths.VaultFilePath),
                StringComparison.OrdinalIgnoreCase))
            return false;

        expectedId = selected.ExpectedVaultId;
        actualId = observedId;
        return true;
    }

    public bool ConfirmSelectedVaultIdentityChange()
    {
        if (_vaultSelectionPreferences is null)
            return false;

        var inspection = _gateFacade.InspectCurrent();
        if (!TryGetSelectedVaultIdentityConflict(inspection, out var expectedId, out var actualId))
        {
            RefreshPathDisplay();
            return false;
        }

        try
        {
            var selected = _vaultSelectionPreferences.GetSelectedVault();
            var replacement = new VaultSelectionReference(Path.GetFullPath(inspection.FilePath), actualId);
            var matchingPin = selected is null
                ? null
                : _vaultSelectionPreferences.GetPinnedVaults().FirstOrDefault(pin =>
                    pin.ExpectedVaultId == expectedId &&
                    string.Equals(Path.GetFullPath(pin.FilePath), Path.GetFullPath(selected.FilePath), StringComparison.OrdinalIgnoreCase));
            if (matchingPin is not null)
                _vaultSelectionPreferences.ReplacePinnedVault(matchingPin, replacement);
            _vaultSelectionPreferences.SetSelectedVault(replacement);
            GateStatusMessage = null;
            RefreshPinnedVaults();
            RefreshPathDisplay();
            return true;
        }
        catch
        {
            GateStatusMessage = Strings.Gate_PinSaveFailed;
            return false;
        }
    }

    public void RefreshDeploymentState()
    {
        if (_deployment is null)
        {
            IsInstalledMode = false;
            HasKnownDeploymentMode = false;
            IsZeroResidueMode = false;
            DeploymentModeLabel = string.Empty;
            return;
        }

        HasKnownDeploymentMode = true;
        IsInstalledMode = _deployment.Mode == DeploymentMode.Installed;
        IsZeroResidueMode = _deployment.IsZeroResidueActive(_gateFacade.CurrentPaths.VaultFilePath);
        DeploymentModeLabel = IsInstalledMode ? Strings.Deployment_InstalledLabel : Strings.Deployment_PortableLabel;
    }

    [RelayCommand]
    public void SwitchLanguage(string cultureCode)
    {
        var normalized = cultureCode.StartsWith("pt", StringComparison.OrdinalIgnoreCase) ? "pt-BR" : "en";
        var culture = CultureInfo.GetCultureInfo(normalized);
        Strings.Culture = culture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        Thread.CurrentThread.CurrentCulture = culture;
        Thread.CurrentThread.CurrentUICulture = culture;

        SelectedLanguageCode = normalized;
        HasUserOverriddenLanguage = true;
        OnPropertyChanged(nameof(IsEnglishSelected));
        OnPropertyChanged(nameof(IsPortugueseSelected));
        RefreshDeploymentState();
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void TogglePublicSettings()
    {
        IsPublicSettingsOpen = !IsPublicSettingsOpen;
        if (IsPublicSettingsOpen)
            RefreshDeploymentState();
    }

    [RelayCommand]
    public void OpenRestoreBackupView()
    {
        IsPublicSettingsOpen = false;
        RefreshDiscovery();
        RestoreStatusMessage = null;
        IsRestoreBackupViewOpen = true;
    }

    [RelayCommand]
    public void OpenVaultRecordComparison()
    {
        if (!CanCompareSelectedBackup)
        {
            VaultRecordComparisonStatusMessage = Strings.Gate_CompareUnavailable;
            return;
        }

        LastVaultRecordComparison = null;
        VaultRecordComparisonSummary = null;
        VaultRecordComparisonStatusMessage = null;
        IsVaultRecordComparisonOpen = true;
        OnPropertyChanged(nameof(VaultRecordComparisonTargetsText));
    }

    [RelayCommand]
    public void CloseVaultRecordComparison()
    {
        _comparisonGeneration++;
        try { _comparisonCts?.Cancel(); } catch { }
        IsVaultRecordComparisonOpen = false;
        IsComparingVaultRecords = false;
        LastVaultRecordComparison = null;
        VaultRecordComparisonSummary = null;
        VaultRecordComparisonStatusMessage = null;
    }

    public async Task<bool> CompareSelectedBackupAsync(
        string principalSecret,
        bool principalUsesRecoveryKey,
        string sourceSecret,
        bool sourceUsesRecoveryKey,
        CancellationToken cancellationToken = default)
    {
        if (HasSelectedVaultIdentityConflict)
        {
            VaultRecordComparisonStatusMessage = SelectedVaultIdentityConflictText ?? Strings.Gate_CompareIdentityChanged;
            return false;
        }

        var selected = SelectedBackupItem;
        var currentPrincipalPath = Path.GetFullPath(_gateFacade.CurrentPaths.VaultFilePath);
        if (!_observedPrincipalIsCompatible ||
            selected?.Item.IsCompatibleWithCurrentApp != true ||
            selected.Item.ComparisonKind != VaultBackupComparisonKind.DifferentLineage ||
            selected.Item.VaultId is not { } expectedSourceId ||
            expectedSourceId == Guid.Empty ||
            _observedPrincipalVaultId is not { } expectedPrincipalId ||
            expectedPrincipalId == Guid.Empty ||
            !string.Equals(_observedPrincipalFilePath, currentPrincipalPath, StringComparison.OrdinalIgnoreCase))
        {
            VaultRecordComparisonStatusMessage = Strings.Gate_CompareUnavailable;
            return false;
        }

        if (string.IsNullOrWhiteSpace(principalSecret) || string.IsNullOrWhiteSpace(sourceSecret))
        {
            VaultRecordComparisonStatusMessage = Strings.Gate_CompareCredentialsRequired;
            return false;
        }

        try { _comparisonCts?.Cancel(); } catch { }
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _comparisonCts = linkedCts;
        var generation = ++_comparisonGeneration;

        IsComparingVaultRecords = true;
        LastVaultRecordComparison = null;
        VaultRecordComparisonSummary = null;
        VaultRecordComparisonStatusMessage = Strings.Gate_CompareProgress;
        try
        {
            var result = await _gateFacade.CompareVaultRecordsAsync(
                expectedPrincipalId,
                principalSecret,
                principalUsesRecoveryKey,
                selected.Item.FilePath,
                expectedSourceId,
                sourceSecret,
                sourceUsesRecoveryKey,
                linkedCts.Token);
            if (linkedCts.IsCancellationRequested || _comparisonGeneration != generation)
                return false;

            if (!result.IsSuccess || result.Value is null)
            {
                VaultRecordComparisonStatusMessage = result.ErrorMessage ?? Strings.Gate_CompareReadFailed;
                return false;
            }

            LastVaultRecordComparison = result.Value;
            VaultRecordComparisonSummary = FormatVaultRecordComparison(result.Value);
            VaultRecordComparisonStatusMessage = Strings.Gate_CompareCompleted;
            return true;
        }
        catch (OperationCanceledException)
        {
            if (_comparisonGeneration == generation)
                VaultRecordComparisonStatusMessage = Strings.Error_Cancelled;
            return false;
        }
        catch
        {
            if (_comparisonGeneration == generation)
                VaultRecordComparisonStatusMessage = Strings.Gate_CompareReadFailed;
            return false;
        }
        finally
        {
            if (_comparisonGeneration == generation)
            {
                _comparisonCts = null;
                IsComparingVaultRecords = false;
            }
        }
    }

    private static string FormatVaultRecordComparison(VaultRecordComparisonReport report)
    {
        var groups = report.Groups
            .Where(group => group.PrincipalRecordCount > 0 || group.SourceRecordCount > 0)
            .Select(group => Strings.Format(
                Strings.Gate_CompareSummaryLine,
                GetComparisonDomainName(group.Domain),
                group.IdenticalRecords,
                group.ChangedRecords,
                group.PrincipalOnlyRecords,
                group.SourceOnlyRecords,
                group.PossibleDuplicateSourceRecords))
            .ToArray();
        return groups.Length == 0 ? Strings.Gate_CompareNoRecords : string.Join(Environment.NewLine, groups);
    }

    private static string GetComparisonDomainName(VaultRecordComparisonDomain domain) => domain switch
    {
        VaultRecordComparisonDomain.Contacts => Strings.Gate_CompareDomainContacts,
        VaultRecordComparisonDomain.Events => Strings.Gate_CompareDomainEvents,
        VaultRecordComparisonDomain.Tasks => Strings.Gate_CompareDomainTasks,
        VaultRecordComparisonDomain.Focus => Strings.Gate_CompareDomainFocus,
        VaultRecordComparisonDomain.Finance => Strings.Gate_CompareDomainFinance,
        VaultRecordComparisonDomain.Subscriptions => Strings.Gate_CompareDomainSubscriptions,
        VaultRecordComparisonDomain.Notes => Strings.Gate_CompareDomainNotes,
        VaultRecordComparisonDomain.Alerts => Strings.Gate_CompareDomainAlerts,
        VaultRecordComparisonDomain.ChangeHistory => Strings.Gate_CompareDomainChangeHistory,
        _ => domain.ToString()
    };

    [RelayCommand]
    public void CloseRestoreBackupView()
    {
        CloseVaultRecordComparison();
        IsRestoreBackupViewOpen = false;
        RestoreStatusMessage = null;
    }

    [RelayCommand]
    public void RefreshDiscovery()
    {
        var report = _gateFacade.DiscoverVaultsAndBackups();
        var currentPath = Path.GetFullPath(_gateFacade.CurrentPaths.VaultFilePath);
        var currentInspection = _gateFacade.InspectCurrent();
        UpdateObservedPrincipal(currentInspection);
        RefreshSelectedVaultIdentityConflict(currentInspection);
        DiscoveredMainVaults.Clear();
        foreach (var item in report.MainVaults)
            DiscoveredMainVaults.Add(new VaultDiscoveryDisplayItem(
                item,
                IsPinned(item),
                string.Equals(Path.GetFullPath(item.FilePath), currentPath, StringComparison.OrdinalIgnoreCase)));

        DiscoveredBackups.Clear();
        foreach (var item in report.BackupFiles)
            DiscoveredBackups.Add(new VaultDiscoveryDisplayItem(item, IsPinned(item), false));

        SelectedBackupItem = DiscoveredBackups.FirstOrDefault(b => b.Item.IsValidMeridianFile && !b.Item.IsNewerThanCurrentApp);
    }

    public VaultBackupDiscoveryItem InspectBackupAgainstPrincipal(string backupFilePath)
    {
        RefreshDiscovery();
        return _gateFacade.InspectBackupAgainstPrincipal(backupFilePath);
    }

    public void AddDiscoveredBackup(VaultBackupDiscoveryItem item)
    {
        var fullPath = Path.GetFullPath(item.FilePath);
        var existing = DiscoveredBackups.FirstOrDefault(entry =>
            string.Equals(Path.GetFullPath(entry.FilePath), fullPath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
            DiscoveredBackups.Remove(existing);

        var displayItem = new VaultDiscoveryDisplayItem(item, IsPinned(item), false);
        DiscoveredBackups.Insert(0, displayItem);
        SelectedBackupItem = displayItem;
    }

    public void RefreshPinnedVaults()
    {
        PinnedVaults.Clear();
        if (_vaultSelectionPreferences is null)
            return;

        foreach (var reference in _vaultSelectionPreferences.GetPinnedVaults())
        {
            var inspection = _gateFacade.InspectFile(reference.FilePath);
            var matchesIdentity = inspection.VaultId == reference.ExpectedVaultId;
            var statusText = inspection.Status == VaultInspectionStatus.NotFound
                ? Strings.Format(Strings.Gate_PinMissing, reference.ExpectedVaultId.ToString("N")[..8])
                : matchesIdentity
                    ? Strings.Format(Strings.Gate_PinReady, reference.ExpectedVaultId.ToString("N")[..8])
                    : Strings.Format(Strings.Gate_PinIdentityChanged, reference.ExpectedVaultId.ToString("N")[..8]);
            var displayName = matchesIdentity && !string.IsNullOrWhiteSpace(inspection.DisplayName)
                ? inspection.DisplayName!
                : VaultPaths.ExtractBaseName(reference.FilePath);
            PinnedVaults.Add(new PinnedVaultDisplayItem(reference, displayName, statusText, matchesIdentity, !matchesIdentity && inspection.Status != VaultInspectionStatus.NotFound));
        }
    }

    private bool IsPinned(VaultBackupDiscoveryItem item) => item.VaultId is { } id &&
        _vaultSelectionPreferences?.GetPinnedVaults().Any(pin =>
            pin.ExpectedVaultId == id &&
            string.Equals(Path.GetFullPath(pin.FilePath), Path.GetFullPath(item.FilePath), StringComparison.OrdinalIgnoreCase)) == true;

    public bool IsPinIdentityConflict(VaultDiscoveryDisplayItem item) =>
        item.Item.VaultId is { } id && _vaultSelectionPreferences?.GetPinnedVaults().FirstOrDefault(pin =>
            string.Equals(Path.GetFullPath(pin.FilePath), Path.GetFullPath(item.FilePath), StringComparison.OrdinalIgnoreCase)) is { } existing &&
        existing.ExpectedVaultId != id;

    public void TogglePinnedVault(VaultDiscoveryDisplayItem item, bool confirmIdentityChange = false)
    {
        if (_vaultSelectionPreferences is null || item.Item.VaultId is not { } id || item.Item.IsBackupFile)
            return;

        var reference = new VaultSelectionReference(Path.GetFullPath(item.FilePath), id);
        var existing = _vaultSelectionPreferences.GetPinnedVaults().FirstOrDefault(pin =>
            string.Equals(Path.GetFullPath(pin.FilePath), reference.FilePath, StringComparison.OrdinalIgnoreCase));
        try
        {
            if (existing is not null && existing.ExpectedVaultId == id)
            {
                _vaultSelectionPreferences.UnpinVault(existing);
            }
            else if (existing is not null)
            {
                if (!confirmIdentityChange)
                {
                    GateStatusMessage = Strings.Gate_PinIdentityChangedPrompt;
                    return;
                }
                _vaultSelectionPreferences.ReplacePinnedVault(existing, reference);
            }
            else
            {
                _vaultSelectionPreferences.PinVault(reference);
            }

            GateStatusMessage = null;
            RefreshPinnedVaults();
            RefreshDiscovery();
        }
        catch
        {
            GateStatusMessage = Strings.Gate_PinSaveFailed;
        }
    }

    public void OpenPinnedVault(PinnedVaultDisplayItem item)
    {
        var inspection = _gateFacade.InspectFile(item.Reference.FilePath);
        if (inspection.VaultId != item.Reference.ExpectedVaultId)
        {
            GateStatusMessage = inspection.Status is
                VaultInspectionStatus.NotFound or VaultInspectionStatus.NotMeridianVault or VaultInspectionStatus.CorruptedHeader
                ? Strings.Gate_PinCannotOpen
                : Strings.Format(Strings.Gate_PinIdentityChanged, item.Reference.ExpectedVaultId.ToString("N")[..8]);
            RefreshPinnedVaults();
            return;
        }

        SelectVaultFile(item.Reference.FilePath);
    }

    public void UnpinVault(PinnedVaultDisplayItem item)
    {
        if (_vaultSelectionPreferences is null)
            return;
        try
        {
            _vaultSelectionPreferences.UnpinVault(item.Reference);
            GateStatusMessage = null;
            RefreshPinnedVaults();
            RefreshDiscovery();
        }
        catch
        {
            GateStatusMessage = Strings.Gate_PinSaveFailed;
        }
    }

    public PinnedVaultReassociationResult ReassociatePinnedVault(
        PinnedVaultDisplayItem item,
        string newFilePath,
        bool confirmIdentityChange)
    {
        if (_vaultSelectionPreferences is null)
            return PinnedVaultReassociationResult.Failed;

        var inspection = _gateFacade.InspectFile(newFilePath);
        if (inspection.VaultId is not { } actualId || inspection.Status is
            VaultInspectionStatus.NotFound or VaultInspectionStatus.NotMeridianVault or VaultInspectionStatus.CorruptedHeader)
        {
            GateStatusMessage = Strings.Gate_PinCannotOpen;
            return PinnedVaultReassociationResult.Failed;
        }

        var replacement = new VaultSelectionReference(Path.GetFullPath(newFilePath), actualId);
        if (actualId != item.Reference.ExpectedVaultId && !confirmIdentityChange)
        {
            GateStatusMessage = Strings.Gate_PinIdentityChangedPrompt;
            return PinnedVaultReassociationResult.NeedsIdentityConfirmation;
        }

        try
        {
            if (!_vaultSelectionPreferences.ReplacePinnedVault(item.Reference, replacement))
            {
                GateStatusMessage = Strings.Gate_PinCannotOpen;
                return PinnedVaultReassociationResult.Failed;
            }

            GateStatusMessage = null;
            RefreshPinnedVaults();
            SelectVaultFile(newFilePath);
            return PinnedVaultReassociationResult.Reassociated;
        }
        catch
        {
            GateStatusMessage = Strings.Gate_PinSaveFailed;
            return PinnedVaultReassociationResult.Failed;
        }
    }

    public void SelectDiscoveredVault(VaultDiscoveryDisplayItem? item)
    {
        if (item is null || item.Item.IsBackupFile || !item.Item.IsValidMeridianFile)
        {
            GateStatusMessage = Strings.Gate_PinCannotOpen;
            return;
        }

        SelectVaultFile(item.FilePath);
        IsCreatingNewVault = false;
    }

    [RelayCommand]
    public void StartNewVaultCreation()
    {
        IsCreatingNewVault = true;
        VaultNameInput = SuggestAvailableVaultName();
        GateStatusMessage = null;
    }

    [RelayCommand]
    public void CancelNewVaultCreation()
    {
        IsCreatingNewVault = false;
        GateStatusMessage = null;
        RefreshPathDisplay();
    }

    private string SuggestAvailableVaultName()
    {
        var baseName = VaultPaths.DefaultVaultBaseName;
        var candidate = baseName;
        var suffix = 2;
        while (File.Exists(VaultPaths.BuildVersionedVaultFilePath(
                   _gateFacade.CurrentPaths.DataDirectory,
                   candidate,
                   VaultPaths.CurrentDefaultSeriesLabel)))
        {
            candidate = $"{baseName} {suffix++}";
        }
        return candidate;
    }

    public void SaveCurrentVaultSelection()
    {
        if (_vaultSelectionPreferences is null)
            return;
        var inspection = _gateFacade.InspectCurrent();
        if (inspection.VaultId is not { } id || inspection.Status is not
            (VaultInspectionStatus.ValidCompatible or VaultInspectionStatus.NeedsUpgrade or VaultInspectionStatus.NewerThanApp))
            return;

        if (TryGetSelectedVaultIdentityConflict(inspection, out _, out _))
        {
            RefreshSelectedVaultIdentityConflict(inspection);
            GateStatusMessage = SelectedVaultIdentityConflictText;
            return;
        }

        try
        {
            _vaultSelectionPreferences.SetSelectedVault(new VaultSelectionReference(inspection.FilePath, id));
            RefreshPinnedVaults();
        }
        catch
        {
            GateStatusMessage = Strings.Gate_PinSaveFailed;
        }
    }

    public void ClearSessionTransientState()
    {
        HasUserOverriddenLanguage = false;
        HasUserOverriddenCurrency = false;
        HasUserOverriddenCountry = false;
        IsCreatingNewVault = false;
        IsRestoreBackupViewOpen = false;
        SelectedBackupItem = null;
        RestoreStatusMessage = null;
        CloseVaultRecordComparison();
    }

    public VaultInspectionResult InspectSelectedVault() => _gateFacade.InspectCurrent();

    public void SelectVaultFile(string vaultFilePath)
    {
        IsCreatingNewVault = false;
        _gateFacade.SelectVaultPath(VaultPaths.ForFile(vaultFilePath));
        RefreshPathDisplay();
        var inspection = _gateFacade.InspectCurrent();
        ApplyHeaderPreferencesFromInspection(inspection, raiseLanguageEvent: true);

        if (inspection.Status == VaultInspectionStatus.NewerThanApp)
        {
            GateStatusMessage = inspection.ErrorMessage ?? FormatNewerVaultMessage(inspection);
        }
        else
        {
            GateStatusMessage = null;
        }
        SaveCurrentVaultSelection();
    }

    public void SelectVaultFolder(string directoryPath)
    {
        IsCreatingNewVault = false;
        var updated = VaultPaths.CreateDefault(directoryPath);
        _gateFacade.SelectVaultPath(updated);
        RefreshPathDisplay();
        var inspection = _gateFacade.InspectCurrent();
        ApplyHeaderPreferencesFromInspection(inspection, raiseLanguageEvent: true);
        SaveCurrentVaultSelection();
    }

    private void ApplyHeaderPreferencesFromInspection(VaultInspectionResult inspection, bool raiseLanguageEvent)
    {
        if (inspection.Status is not (VaultInspectionStatus.ValidCompatible or VaultInspectionStatus.NeedsUpgrade or VaultInspectionStatus.NewerThanApp))
            return;

        if (!HasUserOverriddenLanguage && !string.IsNullOrWhiteSpace(inspection.UiLanguage))
        {
            var normalizedLang = inspection.UiLanguage.StartsWith("pt", StringComparison.OrdinalIgnoreCase) ? "pt-BR" : "en";
            if (!string.Equals(SelectedLanguageCode, normalizedLang, StringComparison.OrdinalIgnoreCase))
            {
                if (raiseLanguageEvent)
                {
                    SwitchLanguage(normalizedLang);
                }
                else
                {
                    var culture = CultureInfo.GetCultureInfo(normalizedLang);
                    Strings.Culture = culture;
                    SelectedLanguageCode = normalizedLang;
                    OnPropertyChanged(nameof(IsEnglishSelected));
                    OnPropertyChanged(nameof(IsPortugueseSelected));
                }
                HasUserOverriddenLanguage = false;
            }
        }

        if (!HasUserOverriddenCurrency && !string.IsNullOrWhiteSpace(inspection.CurrencyCode))
        {
            var normalizedCurrency = DomainPrimitives.NormalizeCurrencyCode(inspection.CurrencyCode);
            if (!string.Equals(SelectedCurrencyCode, normalizedCurrency, StringComparison.OrdinalIgnoreCase))
            {
                SelectedCurrencyCode = normalizedCurrency;
                HasUserOverriddenCurrency = false;
            }
            else
            {
                DomainPrimitives.SetActiveCurrency(normalizedCurrency);
            }
        }

        if (!HasUserOverriddenCountry && !string.IsNullOrWhiteSpace(inspection.DefaultPhoneCountryCode))
        {
            var country = CountryCallingCodeCatalog.FindByDialCode(inspection.DefaultPhoneCountryCode);
            if (!Equals(SelectedCountry, country))
            {
                SelectedCountry = country;
                HasUserOverriddenCountry = false;
            }
            else
            {
                PhoneNormalizer.SetDefaultCountryCallingCode(country.DialCode);
            }
        }
    }

    public async Task<Result> TryUnlockOrPrepareUpgradeAsync(string password)
    {
        var inspection = _gateFacade.InspectCurrent();
        if (TryGetSelectedVaultIdentityConflict(inspection, out _, out _))
        {
            RefreshSelectedVaultIdentityConflict(inspection);
            GateStatusMessage = SelectedVaultIdentityConflictText;
            return Result.Fail(GateStatusMessage ?? Strings.Gate_PinCannotOpen);
        }

        if (inspection.Status == VaultInspectionStatus.NewerThanApp)
        {
            GateStatusMessage = inspection.ErrorMessage ?? FormatNewerVaultMessage(inspection);
            return Result.Fail(GateStatusMessage);
        }

        if (inspection.Status == VaultInspectionStatus.NeedsUpgrade)
        {
            await PreparePremiereUpgradePromptAsync(inspection);
            return Result.Fail(Strings.Format(
                Strings.Vault_SchemaIncompatible,
                inspection.FileName,
                inspection.FileSchemaVersion,
                inspection.AppSupportedSchemaVersion));
        }

        var res = await _gateFacade.UnlockWithPasswordAsync(password);
        GateStatusMessage = res.IsSuccess ? null : res.ErrorMessage;
        if (res.IsSuccess)
        {
            RefreshPathDisplay();
            SaveCurrentVaultSelection();
            VaultUnlocked?.Invoke(this, EventArgs.Empty);
        }
        return res;
    }

    public async Task PreparePremiereUpgradePromptAsync(VaultInspectionResult inspection)
    {
        PremiereSourceVaultPath = inspection.FilePath;
        PremiereFromSeries = string.IsNullOrWhiteSpace(inspection.FileSeriesLabel)
            ? $"v{inspection.FileSchemaVersion}.0"
            : inspection.FileSeriesLabel;
        PremiereToSeries = inspection.AppSeriesLabel;
        PremiereBackupFileName = Path.GetFileName(VaultPaths.BuildSiblingBackupPath(inspection.FilePath, PremiereFromSeries));
        PremiereBodyText = Strings.Format(
            Strings.Gate_PremiereBodyFormat,
            inspection.FileName,
            PremiereFromSeries,
            PremiereToSeries,
            PremiereBackupFileName);
        PremiereProgressText = string.Empty;
        _promotionConfirmation = null;
        PromotionCollisionPreview = null;
        PromotionCollisionStatusText = null;

        try
        {
            var collision = await _gateFacade.PreviewUpgradeCollisionAsync(PremiereSourceVaultPath);
            if (collision is not null)
            {
                ShowPromotionCollision(collision);
                return;
            }
        }
        catch
        {
            GateStatusMessage = Strings.Upgrade_DestinationPreviewFailed;
            return;
        }

        IsPremiereUpgradeOpen = true;
    }

    public async Task<VaultUpgradeResult> ExecutePremiereUpgradeAsync(string secret, bool isRecoveryKey)
    {
        if (IsUpgradingVault)
        {
            return new VaultUpgradeResult(false, null, null, 0, 0, null, null, 0, Strings.Upgrade_ErrorFileInUse);
        }

        IsUpgradingVault = true;
        try
        {
            var progress = new Progress<VaultUpgradeProgress>(p => PremiereProgressText = p.Message);
            var confirmation = _promotionConfirmation;
            _promotionConfirmation = null;
            var res = await _gateFacade.UpgradeAndOpenAsync(
                PremiereSourceVaultPath,
                secret,
                isRecoveryKey,
                progress,
                promotionConfirmation: confirmation);
            if (res.CollisionPreview is not null)
            {
                IsPremiereUpgradeOpen = false;
                ShowPromotionCollision(res.CollisionPreview);
                return res;
            }

            if (!res.Succeeded)
            {
                GateStatusMessage = res.ErrorMessage;
                PremiereProgressText = res.ErrorMessage ?? string.Empty;
                return res;
            }

            IsPremiereUpgradeOpen = false;
            IsPromotionCollisionOpen = false;
            PromotionCollisionPreview = null;
            PremiereProgressText = string.Empty;
            GateStatusMessage = null;
            RefreshPathDisplay();
            SaveCurrentVaultSelection();
            VaultUnlocked?.Invoke(this, EventArgs.Empty);
            return res;
        }
        finally
        {
            IsUpgradingVault = false;
        }
    }

    [RelayCommand]
    public void CancelPremiereUpgrade()
    {
        if (IsUpgradingVault)
            return;
        _promotionConfirmation = null;
        PromotionCollisionPreview = null;
        PromotionCollisionStatusText = null;
        IsPromotionCollisionOpen = false;
        IsPremiereUpgradeOpen = false;
        PremiereProgressText = string.Empty;
    }

    [RelayCommand]
    public void ConfirmPromotionCollisionReplacement()
    {
        if (PromotionCollisionPreview is null || IsUpgradingVault)
            return;

        _promotionConfirmation = PromotionCollisionPreview.ToConfirmation();
        PromotionCollisionPreview = null;
        PromotionCollisionStatusText = null;
        IsPromotionCollisionOpen = false;
        IsPremiereUpgradeOpen = true;
    }

    [RelayCommand]
    public void CancelPromotionCollision() => CancelPremiereUpgrade();

    private void ShowPromotionCollision(VaultUpgradeCollisionPreview preview)
    {
        PromotionCollisionPreview = preview;
        PromotionCollisionStatusText = preview.DestinationChangedSinceReview
            ? Strings.Upgrade_DestinationChangedReviewAgain
            : null;
        IsPromotionCollisionOpen = true;
    }

    public async Task<VaultRestoreResult> RestoreBackupAsync(string backupFilePath, string? secret = null, bool isRecoveryKey = false)
    {
        var inspection = _gateFacade.InspectFile(backupFilePath);
        if (inspection.Status is VaultInspectionStatus.NotMeridianVault or VaultInspectionStatus.CorruptedHeader or VaultInspectionStatus.NotFound)
        {
            var err = inspection.ErrorMessage ?? Strings.Vault_BackupNotValidMeridian;
            RestoreStatusMessage = err;
            return new VaultRestoreResult(false, false, null, 0, null, null, err);
        }

        if (inspection.Status == VaultInspectionStatus.NewerThanApp)
        {
            var err = inspection.ErrorMessage ?? Strings.Format(Strings.Vault_BackupNewerThanApp, inspection.FileSeriesLabel, inspection.AppSeriesLabel);
            RestoreStatusMessage = err;
            return new VaultRestoreResult(false, false, null, inspection.FileSchemaVersion, inspection.FileSeriesLabel, inspection.LastDataWriteAtUtc, err);
        }

        var result = await _gateFacade.RestoreBackupAsync(backupFilePath, secret, isRecoveryKey);
        if (!result.Succeeded)
        {
            RestoreStatusMessage = result.ErrorMessage;
            return result;
        }

        IsRestoreBackupViewOpen = false;
        RefreshPathDisplay();
        if (result.RequiresUpgrade && !string.IsNullOrWhiteSpace(result.RestoredVaultFilePath))
        {
            await PreparePremiereUpgradePromptAsync(_gateFacade.InspectFile(result.RestoredVaultFilePath));
        }

        return result;
    }

    private static string FormatNewerVaultMessage(VaultInspectionResult inspection)
    {
        var lastWrite = inspection.LastDataWriteAtUtc?.ToLocalTime().ToString("dd/MM/yyyy HH:mm") ?? "-";
        return Strings.Format(
            Strings.Vault_SchemaNewerShort,
            inspection.FileSeriesLabel,
            lastWrite,
            inspection.FileSeriesLabel);
    }

    public void RefreshState() => RefreshPathDisplay();

    public VaultInspectionResult InspectFile(string filePath) => _gateFacade.InspectFile(filePath);

    public AppDeploymentInfo? GetDeploymentInfo() => _deployment?.GetInfo();

    public async Task<InstallResult> InstallToComputerAsync(bool replaceExistingIfNewer)
    {
        if (_deployment is null)
            return new InstallResult(false, false, string.Empty, string.Empty, Strings.Common_UnavailableParen);

        var res = await _deployment.InstallToUserAsync(replaceExistingIfNewer);
        RefreshDeploymentState();
        GateStatusMessage = res.Message;
        return res;
    }

    public async Task<Result<string>> ImportVaultFileAsync(string sourceVaultPath)
    {
        if (_deployment is null)
            return Result<string>.Fail(Strings.Common_UnavailableParen);

        var res = await _deployment.ImportVaultFileAsync(sourceVaultPath);
        if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.Value))
        {
            GateStatusMessage = res.ErrorMessage;
            return res;
        }

        SelectVaultFile(res.Value);
        GateStatusMessage = Strings.Format(Strings.Gate_VaultImportedFormat, res.Value);
        return res;
    }
}
