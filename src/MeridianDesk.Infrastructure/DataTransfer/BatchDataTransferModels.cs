using MeridianDesk.Core.Contexts;

namespace MeridianDesk.Infrastructure.DataTransfer;

public enum DataExportFormat
{
    Csv = 0,
    Xlsx = 1,
    Json = 2
}

public sealed record OfficialFieldSpec(
    string Key,
    string LabelEn,
    string LabelPtBr,
    bool Required,
    string Description);

public sealed record BatchOwnerExportFile(
    Guid? OwnerAccountId,
    string OwnerLabel,
    AppDomainCategory Domain,
    DataExportFormat Format,
    IReadOnlyList<string> FilePaths,
    int RecordCount);

public sealed record BatchExportResult(
    AppDomainCategory Domain,
    DataExportFormat Format,
    IReadOnlyList<BatchOwnerExportFile> OwnerFiles,
    int TotalRecordsExported);

public sealed record BatchImportError(
    string SourceFile,
    string SheetName,
    int RowNumber,
    string ColumnName,
    string Message);

public sealed record BatchImportPreview(
    AppDomainCategory Domain,
    DataExportFormat Format,
    int NewCount,
    int UpdatedCount,
    int DuplicateCount,
    IReadOnlyList<BatchImportError> Errors,
    IReadOnlyList<string> DetectedColumns,
    IReadOnlyList<OfficialFieldSpec> OfficialSchema)
{
    public bool CanApply => Errors.Count == 0;
}

public sealed record BatchImportResult(
    bool Applied,
    int InsertedCount,
    int UpdatedCount,
    int SkippedDuplicateCount,
    IReadOnlyList<BatchImportError> Errors);

public enum RecordTransferMode
{
    Copy = 0,
    Move = 1
}

public sealed record IntraVaultCopyMoveResult(
    bool Succeeded,
    RecordTransferMode Mode,
    AppDomainCategory Domain,
    Guid SourceRecordId,
    Guid? DestinationRecordId,
    string? ErrorMessage = null);
