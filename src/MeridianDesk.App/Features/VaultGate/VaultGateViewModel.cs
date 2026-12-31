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
        _selectedCurrencyCode = _selectedLanguageCode == "pt-BR" ? "BRL" : "USD";
        _selectedCountry = CountryCallingCodeCatalog.FindByDialCode(_selectedLanguageCode == "pt-BR" ? "55" : "1");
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
        OnPropertyChanged(nameof(CanToggleCurrentPin));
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

    public bool CanRestoreSelectedBackup =>
        !IsComparingVaultRecords &&
        SelectedBackupItem?.Item is { IsBackupFile: true, IsValidMeridianFile: true, IsCompatibleWithCurrentApp: true, IsNewerThanCurrentApp: false };

    public bool CanCompareSelectedBackup =>
        CanRestoreSelectedBackup &&
        !HasSelectedVaultIdentityConflict &&
        _observedPrincipalIsCompatible &&
        _observedPrincipalVaultId is { } principalId &&
        principalId != Guid.Empty &&
        !string.IsNullOrWhiteSpace(_observedPrincipalFilePath) &&
        SelectedBackupItem?.Item.VaultId is { } sourceId &&
        sourceId != Guid.Empty &&
        !string.Equals(Path.GetFullPath(SelectedBackupItem.FilePath), _observedPrincipalFilePath, StringComparison.OrdinalIgnoreCase);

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
        OnPropertyChanged(nameof(CanRestoreSelectedBackup));
        OnPropertyChanged(nameof(CanCompareSelectedBackup));
        OnPropertyChanged(nameof(VaultRecordComparisonTargetsText));
    }

    partial void OnIsComparingVaultRecordsChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRestoreSelectedBackup));
        OnPropertyChanged(nameof(CanCompareSelectedBackup));
    }

    partial void OnLastVaultRecordComparisonChanged(VaultRecordComparisonReport? value) =>
        OnPropertyChanged(nameof(VaultRecordComparisonTargetsText));

    [ObservableProperty] private string? _gateStatusMessage;

    // Deployment Mode
    [ObservableProperty] private bool _isInstalledMode;
    [ObservableProperty] private bool _hasKnownDeploymentMode;
    [ObservableProperty] private bool _isPortableMode;
    [ObservableProperty] private string _deploymentModeLabel = string.Empty;

    public IReadOnlyList<CurrencyOption> AvailableCurrencies => DomainPrimitives.SupportedCurrencies;
    public ObservableCollection<CountryCallingCode> FilteredCountries { get; } = [];
    public string SelectedPhoneCountryCode => SelectedCountry?.DialCode ?? CountryCallingCodeCatalog.DefaultDialCode;

    public ObservableCollection<VaultDiscoveryDisplayItem> DiscoveredMainVaults { get; } = [];
    public ObservableCollection<VaultDiscoveryDisplayItem> DiscoveredBackups { get; } = [];
    public ObservableCollection<PinnedVaultDisplayItem> RecentVaults { get; } = [];
    public ObservableCollection<PinnedVaultDisplayItem> PinnedVaults { get; } = [];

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

    public string CreationFolder => _gateFacade.CurrentPaths.DataDirectory;

    public void RefreshPathDisplay()
    {
        OnPropertyChanged(nameof(CreationFolder));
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
            VaultInspectionStatus.ValidCompatible or VaultInspectionStatus.NewerThanApp)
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

        UpdateCurrentPin();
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
            IsPortableMode = false;
            DeploymentModeLabel = string.Empty;
            return;
        }

        HasKnownDeploymentMode = true;
        IsInstalledMode = _deployment.Mode == DeploymentMode.Installed;
        IsPortableMode = _deployment.IsPortableMode(_gateFacade.CurrentPaths.VaultFilePath);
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
        if (!VaultExists || IsCreatingNewVault)
        {
            if (!HasUserOverriddenCurrency)
            {
                SelectedCurrencyCode = normalized == "pt-BR" ? "BRL" : "USD";
                HasUserOverriddenCurrency = false;
            }
            if (!HasUserOverriddenCountry)
            {
                SelectedCountry = CountryCallingCodeCatalog.FindByDialCode(normalized == "pt-BR" ? "55" : "1");
                HasUserOverriddenCountry = false;
            }
        }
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
            selected.Item.VaultId is not { } expectedSourceId ||
            expectedSourceId == Guid.Empty ||
            _observedPrincipalVaultId is not { } expectedPrincipalId ||
            expectedPrincipalId == Guid.Empty ||
            !string.Equals(_observedPrincipalFilePath, currentPrincipalPath, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFullPath(selected.FilePath), currentPrincipalPath, StringComparison.OrdinalIgnoreCase))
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
                string.Equals(Path.GetFullPath(item.FilePath), currentPath, StringComparison.OrdinalIgnoreCase)));

        DiscoveredBackups.Clear();
        foreach (var item in report.BackupFiles)
            DiscoveredBackups.Add(new VaultDiscoveryDisplayItem(item, false));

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

        var displayItem = new VaultDiscoveryDisplayItem(item, false);
        DiscoveredBackups.Insert(0, displayItem);
        SelectedBackupItem = displayItem;
    }

    [ObservableProperty] private VaultSelectionReference? _currentRecentVault;

    public void RefreshPinnedVaults()
    {
        CurrentRecentVault = null;
        RecentVaults.Clear();
        PinnedVaults.Clear();
        if (_vaultSelectionPreferences is null)
            return;

        var pins = _vaultSelectionPreferences.GetPinnedVaults();
        PopulateVaultList(pins, PinnedVaults);
        UpdateCurrentPin();
        var recent = _vaultSelectionPreferences.GetRecentVaults();
        if (VaultExists)
            CurrentRecentVault = recent.FirstOrDefault(item => string.Equals(item.FilePath,
                _gateFacade.CurrentPaths.VaultFilePath, StringComparison.OrdinalIgnoreCase));
        PopulateVaultList(recent.Except(pins).Where(item => item != CurrentRecentVault), RecentVaults);
    }

    private void PopulateVaultList(IEnumerable<VaultSelectionReference> references, ObservableCollection<PinnedVaultDisplayItem> target)
    {
        foreach (var reference in references)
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
            target.Add(new PinnedVaultDisplayItem(reference, displayName, statusText, matchesIdentity, !matchesIdentity && inspection.Status != VaultInspectionStatus.NotFound));
        }
    }

    private VaultSelectionReference? CurrentPin => PinnedVaults
        .FirstOrDefault(item => string.Equals(item.FilePath, _observedPrincipalFilePath, StringComparison.OrdinalIgnoreCase))?.Reference;

    public bool CanToggleCurrentPin => _vaultSelectionPreferences is not null && !HasSelectedVaultSelectionWarning &&
        _observedPrincipalVaultId.HasValue && _observedPrincipalFilePath is not null;

    public bool HasPinIdentityConflict => CurrentPin is { } pin && pin.ExpectedVaultId != _observedPrincipalVaultId;

    public bool IsCurrentVaultPinned => CurrentPin is { } pin && pin.ExpectedVaultId == _observedPrincipalVaultId;

    private void UpdateCurrentPin()
    {
        OnPropertyChanged(nameof(CanToggleCurrentPin));
        OnPropertyChanged(nameof(IsCurrentVaultPinned));
    }

    public void ToggleCurrentPin(bool confirmIdentityChange = false)
    {
        if (!CanToggleCurrentPin || _vaultSelectionPreferences is null ||
            _observedPrincipalVaultId is not { } id || _observedPrincipalFilePath is not { } path)
            return;

        var inspection = _gateFacade.InspectCurrent();
        if (inspection.VaultId != id || !string.Equals(Path.GetFullPath(inspection.FilePath), path, StringComparison.OrdinalIgnoreCase))
        {
            RefreshPathDisplay();
            GateStatusMessage = Strings.Gate_PinCannotOpen;
            return;
        }

        var reference = new VaultSelectionReference(path, id);
        var existing = CurrentPin;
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

    public void ForgetRecentVault(PinnedVaultDisplayItem item) => ForgetRecentVault(item.Reference);

    public void ForgetRecentVault(VaultSelectionReference reference)
    {
        if (_vaultSelectionPreferences is null)
            return;
        try
        {
            if (!_vaultSelectionPreferences.RemoveRecentVault(reference))
                return;

            if (string.Equals(_gateFacade.CurrentPaths.VaultFilePath, reference.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                var next = _vaultSelectionPreferences.GetSelectedVault();
                if (next is not null)
                    SelectVaultFile(next.FilePath);
                else
                    VaultExists = false;
            }
            RefreshPinnedVaults();
        }
        catch
        {
            GateStatusMessage = Strings.Gate_PinSaveFailed;
        }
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
        VaultNameInput = string.Empty;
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
            (VaultInspectionStatus.ValidCompatible or VaultInspectionStatus.NewerThanApp))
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
        if (inspection.Status is not (VaultInspectionStatus.ValidCompatible or VaultInspectionStatus.NewerThanApp))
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

    public async Task<VaultRestoreResult> RestoreBackupAsync(string backupFilePath, string? secret = null, bool isRecoveryKey = false)
    {
        var inspection = _gateFacade.InspectFile(backupFilePath);
        if (inspection.Status is VaultInspectionStatus.NotMeridianVault or VaultInspectionStatus.CorruptedHeader or VaultInspectionStatus.NotFound)
        {
            var err = inspection.ErrorMessage ?? Strings.Vault_BackupNotValidMeridian;
            RestoreStatusMessage = err;
            return new VaultRestoreResult(false, null, 0, null, null, err);
        }

        if (inspection.Status == VaultInspectionStatus.NewerThanApp)
        {
            var err = inspection.ErrorMessage ?? Strings.Format(Strings.Vault_BackupNewerThanApp, inspection.FileSeriesLabel, inspection.AppSeriesLabel);
            RestoreStatusMessage = err;
            return new VaultRestoreResult(false, null, inspection.FileSchemaVersion, inspection.FileSeriesLabel, inspection.LastDataWriteAtUtc, err);
        }

        var result = await _gateFacade.RestoreBackupAsync(backupFilePath, secret, isRecoveryKey);
        if (!result.Succeeded)
        {
            RestoreStatusMessage = result.ErrorMessage;
            return result;
        }

        IsRestoreBackupViewOpen = false;
        RefreshPathDisplay();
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
