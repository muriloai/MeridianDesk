using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.DataTransfer;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Infrastructure.Vault;

namespace MeridianDesk.App.ViewModels;

public sealed record BatchDomainChoice(AppDomainCategory Domain, string Label);
public sealed record BatchFormatChoice(DataExportFormat Format, string Label);

public sealed partial class BatchColumnMappingRow : ObservableObject
{
    public string SourceColumn { get; }
    public IReadOnlyList<string> TargetOptions { get; }

    [ObservableProperty] private string _selectedTarget;

    public BatchColumnMappingRow(string sourceColumn, IReadOnlyList<string> targetOptions, string initialTarget)
    {
        SourceColumn = sourceColumn;
        TargetOptions = targetOptions;
        _selectedTarget = initialTarget;
    }
}

public sealed partial class MainViewModel
{
    private readonly BatchDataTransferService _batchDataTransfer = new();
    private readonly IntraVaultRecordCopyMoveService _intraVaultCopyMove = new();
    private IReadOnlyList<string> _pendingBatchImportFiles = [];

    // ── Drive Backup Promotion & Full Drive Deletion ─────────────────────────────────────────
    [ObservableProperty] private bool _isFullDriveDeletionOpen;
    [ObservableProperty] private DriveDeletionPreview? _fullDriveDeletionPreview;
    [ObservableProperty] private string _fullDriveDeletionTypedPhrase = string.Empty;

    public string FullDriveDeletionInventoryText => FullDriveDeletionPreview is null
        ? string.Empty
        : Strings.Format(
            Strings.SyncUI_DeleteAllDriveInventoryFormat,
            FullDriveDeletionPreview.TotalFiles,
            FullDriveDeletionPreview.ActiveStreamFiles,
            FullDriveDeletionPreview.ManualBackupFiles,
            FullDriveDeletionPreview.KeyAndManifestFiles);

    public string FullDriveDeletionPhrasePromptText => FullDriveDeletionPreview is null
        ? string.Empty
        : Strings.Format(Strings.SyncUI_DeleteAllDrivePhrasePromptFormat, FullDriveDeletionPreview.RequiredConfirmationPhrase);

    partial void OnFullDriveDeletionPreviewChanged(DriveDeletionPreview? value)
    {
        OnPropertyChanged(nameof(FullDriveDeletionInventoryText));
        OnPropertyChanged(nameof(FullDriveDeletionPhrasePromptText));
    }

    [RelayCommand]
    public void RequestPromoteManualCloudBackup(ManualCloudBackupDisplayItem? item)
    {
        var account = SelectedPrivateVaultAccount;
        if (account is null || item is null)
            return;

        var backupId = item.Info.BackupId;
        OpenConfirmActionModal(
            Strings.SyncUI_PromoteBackupTitle,
            Strings.Format(Strings.SyncUI_PromoteBackupBodyFormat, backupId),
            [item.SummaryText],
            Strings.SyncUI_PromoteBackupButton,
            isDanger: false,
            async () =>
            {
                var promoted = await _googleSync.PromoteManualCloudBackupToActiveAsync(account.Id, backupId);
                if (promoted.Promoted)
                {
                    StatusMessage = Strings.Format(
                        Strings.SyncUI_PromoteBackupDoneFormat,
                        backupId,
                        promoted.PreservedPreviousBackupId ?? "—");
                    await LoadManualCloudBackupsAsync();
                    await RefreshSyncAuditIndicatorsAsync();
                }
            });
    }

    [RelayCommand]
    public async Task OpenFullDriveDeletionAsync()
    {
        var account = SelectedPrivateVaultAccount;
        if (account is null || IsLoadingPrivateVaultConflicts)
            return;

        IsLoadingPrivateVaultConflicts = true;
        try
        {
            FullDriveDeletionPreview = await _googleSync.PreviewFullDriveDeletionAsync(account.Id);
            FullDriveDeletionTypedPhrase = string.Empty;
            IsFullDriveDeletionOpen = true;
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("PrivateVault", "OpenFullDriveDeletionAsync", ex, account.Id.ToString("N"));
            StatusMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_LoadPrivateVaultAudit, Strings.Error_Cancelled, Strings.Error_Unauthorized, Strings.Error_Forbidden);
        }
        finally
        {
            IsLoadingPrivateVaultConflicts = false;
        }
    }

    [RelayCommand]
    public void CancelFullDriveDeletion()
    {
        IsFullDriveDeletionOpen = false;
        FullDriveDeletionPreview = null;
        FullDriveDeletionTypedPhrase = string.Empty;
    }

    [RelayCommand]
    public Task ConfirmFullDriveDeletionAsync()
    {
        var account = SelectedPrivateVaultAccount;
        if (account is null || FullDriveDeletionPreview is null || IsLoadingPrivateVaultConflicts)
            return Task.CompletedTask;

        return _actionGate.TryRunAsync($"vault:delete-all-drive:{account.Id:N}", async () =>
        {
            IsLoadingPrivateVaultConflicts = true;
            try
            {
                var result = await _googleSync.DeleteAllMeridianDriveDataAsync(account.Id, FullDriveDeletionTypedPhrase);
                if (!result.Deleted)
                {
                    StatusMessage = result.Message ?? Strings.PrivateVault_DeletePhraseMismatch;
                    return;
                }

                IsFullDriveDeletionOpen = false;
                FullDriveDeletionPreview = null;
                FullDriveDeletionTypedPhrase = string.Empty;
                ManualCloudBackups.Clear();
                IsPrivateVaultPreviewOpen = false;
                PrivateVaultPreview = null;
                StatusMessage = Strings.Format(Strings.SyncUI_DeleteAllDriveDoneFormat, result.FilesDeleted);
                await RefreshSyncAuditIndicatorsAsync();
            }
            catch (Exception ex)
            {
                AppDiagnosticLog.Default.RecordException("PrivateVault", "ConfirmFullDriveDeletionAsync", ex, account.Id.ToString("N"));
                StatusMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_UpdatePrivateVaultFailed, Strings.Error_Cancelled, Strings.Error_Unauthorized, Strings.Error_Forbidden);
            }
            finally
            {
                IsLoadingPrivateVaultConflicts = false;
            }
        });
    }

    // ── Batch Export & Import (7 Domains × CSV / XLSX / JSON) ────────────────────────────────
    public IReadOnlyList<BatchDomainChoice> BatchTransferDomains { get; } =
    [
        new(AppDomainCategory.Contacts, Strings.Nav_Contacts),
        new(AppDomainCategory.Calendar, Strings.Schedule_TabCalendar),
        new(AppDomainCategory.Tasks, Strings.Schedule_TabTasks),
        new(AppDomainCategory.Notes, Strings.Nav_Notes),
        new(AppDomainCategory.Finance, Strings.Nav_Finance),
        new(AppDomainCategory.Subscriptions, Strings.Nav_Subscriptions),
        new(AppDomainCategory.Focus, Strings.Gate_CompareDomainFocus)
    ];

    public IReadOnlyList<BatchFormatChoice> BatchTransferFormats { get; } =
    [
        new(DataExportFormat.Xlsx, "Excel (.xlsx)"),
        new(DataExportFormat.Csv, "CSV (.csv)"),
        new(DataExportFormat.Json, "JSON (.json)")
    ];

    [ObservableProperty] private AppDomainCategory _selectedBatchDomain = AppDomainCategory.Contacts;
    [ObservableProperty] private DataExportFormat _selectedBatchFormat = DataExportFormat.Xlsx;
    [ObservableProperty] private OwnerChoice? _selectedBatchTargetOwner;
    [ObservableProperty] private string _batchTransferStatusText = string.Empty;
    [ObservableProperty] private bool _isBatchImportPreviewOpen;
    [ObservableProperty] private bool _canApplyBatchImport;
    [ObservableProperty] private string _batchImportPreviewSummaryText = string.Empty;

    public ObservableCollection<string> BatchImportErrorLines { get; } = [];
    public ObservableCollection<BatchColumnMappingRow> BatchColumnMappingRows { get; } = [];

    private const string IgnoreColumnToken = "(Ignorar / Ignore)";

    public async Task ExportBatchByOwnerAsync(string outputDirectory)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
            return;
        try
        {
            using var db = _vaultSession.CreateDbContext();
            var result = await _batchDataTransfer.ExportByOwnerAsync(db, SelectedBatchDomain, SelectedBatchFormat, outputDirectory);
            BatchTransferStatusText = Strings.Format(Strings.Settings_BatchExportDoneFormat, result.TotalRecordsExported, result.OwnerFiles.Count);
            StatusMessage = BatchTransferStatusText;
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("BatchTransfer", "ExportBatchByOwnerAsync", ex);
            BatchTransferStatusText = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_UnexpectedOperation, Strings.Error_Cancelled);
            StatusMessage = BatchTransferStatusText;
        }
    }

    public async Task GenerateBatchTemplateAsync(string outputDirectory, bool includeSample)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
            return;
        try
        {
            var isPt = Strings.Culture?.Name?.StartsWith("pt", StringComparison.OrdinalIgnoreCase) == true;
            var path = await _batchDataTransfer.GenerateOfficialTemplateAsync(
                SelectedBatchDomain, SelectedBatchFormat, outputDirectory, includeSample, portugueseHeaders: isPt);
            BatchTransferStatusText = Strings.Format(Strings.Settings_BatchTemplateDoneFormat, path);
            StatusMessage = BatchTransferStatusText;
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("BatchTransfer", "GenerateBatchTemplateAsync", ex);
            BatchTransferStatusText = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_UnexpectedOperation, Strings.Error_Cancelled);
            StatusMessage = BatchTransferStatusText;
        }
    }

    public async Task PreviewBatchImportAsync(IReadOnlyList<string> filePaths, bool preserveManualMapping = false)
    {
        if (filePaths.Count == 0)
            return;

        _pendingBatchImportFiles = filePaths.ToList();
        var mapping = preserveManualMapping ? BuildCurrentColumnMapping() : null;
        var targetOwnerId = SelectedBatchTargetOwner?.AccountId;

        try
        {
            using var db = _vaultSession.CreateDbContext();
            var preview = await _batchDataTransfer.PreviewImportAsync(
                db, SelectedBatchDomain, SelectedBatchFormat, _pendingBatchImportFiles, targetOwnerId, mapping);

            if (!preserveManualMapping)
            {
                BatchColumnMappingRows.Clear();
                var targetOptions = new List<string> { IgnoreColumnToken };
                targetOptions.AddRange(preview.OfficialSchema.Select(f => f.Key));

                foreach (var col in preview.DetectedColumns)
                {
                    var matched = preview.OfficialSchema.FirstOrDefault(f =>
                        string.Equals(f.Key, col, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(f.LabelEn, col, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(f.LabelPtBr, col, StringComparison.OrdinalIgnoreCase))?.Key;
                    BatchColumnMappingRows.Add(new BatchColumnMappingRow(col, targetOptions, matched ?? IgnoreColumnToken));
                }
            }

            BatchImportErrorLines.Clear();
            foreach (var err in preview.Errors.Take(25))
            {
                BatchImportErrorLines.Add($"{err.SourceFile} [{err.SheetName}] L{err.RowNumber} ({err.ColumnName}): {err.Message}");
            }

            BatchImportPreviewSummaryText = Strings.Format(
                Strings.Settings_BatchPreviewSummaryFormat,
                preview.NewCount,
                preview.DuplicateCount,
                preview.Errors.Count);
            CanApplyBatchImport = preview.CanApply;
            IsBatchImportPreviewOpen = true;
            BatchTransferStatusText = BatchImportPreviewSummaryText;
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("BatchTransfer", "PreviewBatchImportAsync", ex);
            BatchTransferStatusText = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_UnexpectedOperation, Strings.Error_Cancelled);
            StatusMessage = BatchTransferStatusText;
        }
    }

    [RelayCommand]
    public Task RevalidateBatchImportPreviewAsync() =>
        PreviewBatchImportAsync(_pendingBatchImportFiles, preserveManualMapping: true);

    [RelayCommand]
    public void CancelBatchImportPreview()
    {
        IsBatchImportPreviewOpen = false;
        CanApplyBatchImport = false;
        _pendingBatchImportFiles = [];
        BatchImportErrorLines.Clear();
        BatchColumnMappingRows.Clear();
        BatchImportPreviewSummaryText = string.Empty;
    }

    [RelayCommand]
    public async Task ApplyBatchImportAsync()
    {
        if (_pendingBatchImportFiles.Count == 0 || !CanApplyBatchImport)
            return;

        var targetOwnerId = SelectedBatchTargetOwner?.AccountId;
        var mapping = BuildCurrentColumnMapping();
        try
        {
            using var db = _vaultSession.CreateDbContext();
            var result = await _batchDataTransfer.ApplyImportAsync(
                db, SelectedBatchDomain, SelectedBatchFormat, _pendingBatchImportFiles, targetOwnerId, mapping);

            if (!result.Applied)
            {
                BatchImportErrorLines.Clear();
                foreach (var err in result.Errors.Take(25))
                    BatchImportErrorLines.Add($"{err.SourceFile} [{err.SheetName}] L{err.RowNumber} ({err.ColumnName}): {err.Message}");
                CanApplyBatchImport = false;
                return;
            }

            CancelBatchImportPreview();
            BatchTransferStatusText = Strings.Format(Strings.Settings_BatchImportDoneFormat, result.InsertedCount, result.SkippedDuplicateCount);
            StatusMessage = BatchTransferStatusText;
            await RefreshCurrentSectionAsync();
            await RefreshDashboardIndicatorsAsync();
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("BatchTransfer", "ApplyBatchImportAsync", ex);
            BatchTransferStatusText = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_UnexpectedOperation, Strings.Error_Cancelled);
            StatusMessage = BatchTransferStatusText;
        }
    }

    public async Task<Result<BatchExportResult>> ExportFromOtherVaultReadOnlyAsync(
        string vaultFilePath,
        string secret,
        bool isRecoveryKey,
        AppDomainCategory domain,
        DataExportFormat format,
        string outputDirectory)
    {
        return await _batchDataTransfer.ExportFromVaultFileReadOnlyAsync(
            vaultFilePath, secret, isRecoveryKey, domain, format, outputDirectory);
    }

    private Dictionary<string, string?>? BuildCurrentColumnMapping()
    {
        if (BatchColumnMappingRows.Count == 0)
            return null;

        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in BatchColumnMappingRows)
        {
            map[row.SourceColumn] = string.Equals(row.SelectedTarget, IgnoreColumnToken, StringComparison.Ordinal)
                ? null
                : row.SelectedTarget;
        }
        return map;
    }

    private void ResetDataTransferAndDriveManagementState()
    {
        CancelFullDriveDeletion();
        CancelBatchImportPreview();
        BatchTransferStatusText = string.Empty;
    }
}
