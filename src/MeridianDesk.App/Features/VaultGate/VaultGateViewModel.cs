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

/// <summary>
/// Strictly public pre-login ViewModel. Has zero dependencies on unlocked vault sessions,
/// database contexts, OAuth credentials, or restricted workspace settings.
/// </summary>
public sealed partial class VaultGateViewModel : ObservableObject
{
    private readonly IVaultGateFacade _gateFacade;
    private readonly IAppDeploymentEnvironment? _deployment;

    public event EventHandler? LanguageChanged;
    public event EventHandler? VaultUnlocked;

    public VaultGateViewModel(
        IVaultGateFacade gateFacade,
        IAppDeploymentEnvironment? deployment = null)
    {
        _gateFacade = gateFacade;
        _deployment = deployment;

        var initialCulture = Strings.Culture?.Name ?? "en";
        _selectedLanguageCode = initialCulture.StartsWith("pt", StringComparison.OrdinalIgnoreCase) ? "pt-BR" : "en";
        _selectedCurrencyCode = DomainPrimitives.ActiveCurrencyCode;
        _selectedCountry = CountryCallingCodeCatalog.FindByDialCode(PhoneNormalizer.ActiveDefaultCountryCallingCode);
        foreach (var country in CountryCallingCodeCatalog.All)
            FilteredCountries.Add(country);

        RefreshPathDisplay();
        ApplyHeaderPreferencesFromInspection(_gateFacade.InspectCurrent(), raiseLanguageEvent: false);
        RefreshDeploymentState();
    }

    [ObservableProperty] private string _selectedLanguageCode;
    [ObservableProperty] private bool _hasUserOverriddenLanguage;
    [ObservableProperty] private string _selectedCurrencyCode = DomainPrimitives.DefaultCurrencyCode;
    [ObservableProperty] private bool _hasUserOverriddenCurrency;
    [ObservableProperty] private string _countrySearchText = string.Empty;
    [ObservableProperty] private CountryCallingCode _selectedCountry;
    [ObservableProperty] private bool _hasUserOverriddenCountry;
    [ObservableProperty] private bool _vaultExists;
    [ObservableProperty] private string _vaultDirectoryDisplay = string.Empty;
    [ObservableProperty] private string _vaultFolderName = Strings.Common_DefaultVaultName;
    [ObservableProperty] private string _vaultDisplayName = Strings.Common_DefaultVaultName;
    [ObservableProperty] private string _vaultNameInput = VaultPaths.DefaultVaultBaseName;

    // Discreet Public Settings & Comparative Restore View
    [ObservableProperty] private bool _isPublicSettingsOpen;
    [ObservableProperty] private bool _isRestoreBackupViewOpen;
    [ObservableProperty] private VaultBackupDiscoveryItem? _selectedBackupItem;
    [ObservableProperty] private string? _restoreStatusMessage;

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

    public ObservableCollection<VaultBackupDiscoveryItem> DiscoveredMainVaults { get; } = [];
    public ObservableCollection<VaultBackupDiscoveryItem> DiscoveredBackups { get; } = [];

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
        RefreshDeploymentState();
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
    public void CloseRestoreBackupView()
    {
        IsRestoreBackupViewOpen = false;
        RestoreStatusMessage = null;
    }

    [RelayCommand]
    public void RefreshDiscovery()
    {
        var report = _gateFacade.DiscoverVaultsAndBackups();
        DiscoveredMainVaults.Clear();
        foreach (var item in report.MainVaults)
            DiscoveredMainVaults.Add(item);

        DiscoveredBackups.Clear();
        foreach (var item in report.BackupFiles)
            DiscoveredBackups.Add(item);

        SelectedBackupItem = DiscoveredBackups.FirstOrDefault(b => b.IsValidMeridianFile && !b.IsNewerThanCurrentApp);
    }

    public VaultInspectionResult InspectSelectedVault() => _gateFacade.InspectCurrent();

    public void SelectVaultFile(string vaultFilePath)
    {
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
    }

    public void SelectVaultFolder(string directoryPath)
    {
        var updated = VaultPaths.CreateDefault(directoryPath);
        _gateFacade.SelectVaultPath(updated);
        RefreshPathDisplay();
        ApplyHeaderPreferencesFromInspection(_gateFacade.InspectCurrent(), raiseLanguageEvent: true);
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
