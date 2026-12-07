using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MeridianDesk.Core.Common;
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

        var initialCulture = Strings.Culture?.Name ?? CultureInfo.CurrentUICulture.Name;
        _selectedLanguageCode = initialCulture.StartsWith("pt", StringComparison.OrdinalIgnoreCase) ? "pt-BR" : "en";
        RefreshPathDisplay();
        RefreshDeploymentState();
    }

    [ObservableProperty] private string _selectedLanguageCode;
    [ObservableProperty] private bool _hasUserOverriddenLanguage;
    [ObservableProperty] private bool _vaultExists;
    [ObservableProperty] private string _vaultDirectoryDisplay = string.Empty;
    [ObservableProperty] private string _vaultFolderName = Strings.Common_DefaultVaultName;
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
    [ObservableProperty] private string? _gateStatusMessage;

    // Deployment Mode
    [ObservableProperty] private bool _isInstalledMode;
    [ObservableProperty] private bool _isZeroResidueMode = true;
    [ObservableProperty] private string _deploymentBadgeText = Strings.Gate_PortableModeBadge;

    public ObservableCollection<VaultBackupDiscoveryItem> DiscoveredMainVaults { get; } = [];
    public ObservableCollection<VaultBackupDiscoveryItem> DiscoveredBackups { get; } = [];

    public bool IsEnglishSelected => string.Equals(SelectedLanguageCode, "en", StringComparison.OrdinalIgnoreCase);
    public bool IsPortugueseSelected => SelectedLanguageCode.StartsWith("pt", StringComparison.OrdinalIgnoreCase);

    public void RefreshPathDisplay()
    {
        VaultExists = _gateFacade.VaultExists;
        VaultDirectoryDisplay = _gateFacade.CurrentPaths.VaultFilePath;
        VaultFolderName = _gateFacade.CurrentPaths.GetFolderLabel();
        RefreshDeploymentState();
    }

    public void RefreshDeploymentState()
    {
        if (_deployment is null)
        {
            IsInstalledMode = false;
            IsZeroResidueMode = true;
            DeploymentBadgeText = Strings.Gate_PortableModeBadge;
            return;
        }

        IsInstalledMode = _deployment.Mode == DeploymentMode.Installed;
        IsZeroResidueMode = _deployment.IsZeroResidueActive(_gateFacade.CurrentPaths.VaultFilePath);
        DeploymentBadgeText = IsInstalledMode ? Strings.Gate_InstalledModeBadge : Strings.Gate_PortableModeBadge;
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
        if (!HasUserOverriddenLanguage && !string.IsNullOrWhiteSpace(inspection.UiLanguage))
        {
            var normalized = inspection.UiLanguage.StartsWith("pt", StringComparison.OrdinalIgnoreCase) ? "pt-BR" : "en";
            if (!string.Equals(SelectedLanguageCode, normalized, StringComparison.OrdinalIgnoreCase))
            {
                SwitchLanguage(normalized);
                HasUserOverriddenLanguage = false;
            }
        }

        if (inspection.Status == VaultInspectionStatus.NewerThanApp)
        {
            var lastWrite = inspection.LastDataWriteAtUtc?.ToLocalTime().ToString("dd/MM/yyyy HH:mm") ?? "-";
            GateStatusMessage = Strings.Format(
                Strings.Vault_SchemaNewerShort,
                inspection.FileSeriesLabel,
                lastWrite,
                inspection.FileSeriesLabel);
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
    }

    public async Task<Result> TryUnlockOrPrepareUpgradeAsync(string password)
    {
        var inspection = _gateFacade.InspectCurrent();
        if (inspection.Status == VaultInspectionStatus.NewerThanApp)
        {
            var lastWrite = inspection.LastDataWriteAtUtc?.ToLocalTime().ToString("dd/MM/yyyy HH:mm") ?? "-";
            GateStatusMessage = Strings.Format(
                Strings.Vault_SchemaNewerShort,
                inspection.FileSeriesLabel,
                lastWrite,
                inspection.FileSeriesLabel);
            return Result.Fail(GateStatusMessage);
        }

        if (inspection.Status is VaultInspectionStatus.NeedsUpgrade or VaultInspectionStatus.LegacyFlatNeedsUpgrade)
        {
            PreparePremiereUpgradePrompt(inspection);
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

    public void PreparePremiereUpgradePrompt(VaultInspectionResult inspection)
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
            var res = await _gateFacade.UpgradeAndOpenAsync(PremiereSourceVaultPath, secret, isRecoveryKey, progress);
            if (!res.Succeeded)
            {
                GateStatusMessage = res.ErrorMessage;
                PremiereProgressText = res.ErrorMessage ?? string.Empty;
                return res;
            }

            IsPremiereUpgradeOpen = false;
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
        IsPremiereUpgradeOpen = false;
        PremiereProgressText = string.Empty;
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
            var err = Strings.Format(Strings.Vault_BackupNewerThanApp, inspection.FileSeriesLabel, inspection.AppSeriesLabel);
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
            PreparePremiereUpgradePrompt(_gateFacade.InspectFile(result.RestoredVaultFilePath));
        }

        return result;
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
