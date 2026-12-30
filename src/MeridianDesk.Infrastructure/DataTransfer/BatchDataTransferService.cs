using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Focus;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.DataTransfer;

/// <summary>
/// Full batch export, template generation, validated import with manual column mapping,
/// and strictly read-only vault file export across all 7 user domains in CSV, Excel (.xlsx), and JSON.
/// Never exports OAuth tokens, refresh tokens, encryption keys, outbox rows, conflict snapshots, or sync cursors.
/// </summary>
public sealed class BatchDataTransferService(TimeProvider? timeProvider = null)
{
    private const string ItemSeparator = " || ";
    private const string PartSeparator = " | ";
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    private static readonly JsonSerializerOptions JsonWriteOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions JsonReadOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public IReadOnlyList<OfficialFieldSpec> GetOfficialSchema(AppDomainCategory domain) => domain switch
    {
        AppDomainCategory.Contacts =>
        [
            new("FullName", "Full Name", "Nome Completo", true, "Contact full name"),
            new("Nickname", "Nickname", "Apelido", false, "Optional nickname"),
            new("Birthday", "Birthday", "Aniversário", false, "YYYY-MM-DD or MM-DD"),
            new("MuteBirthdays", "Mute Birthdays", "Silenciar Aniversários", false, "true/false"),
            new("ExcludeFromGoogleSync", "Keep Local Only", "Somente Local", false, "true/false"),
            new("Notes", "Notes", "Observações", false, "Free-form notes"),
            new("Phones", "Phones", "Telefones", false, "Label | Number | WhatsApp separated by ||"),
            new("Emails", "Emails", "E-mails", false, "Label | Email separated by ||"),
            new("Addresses", "Addresses", "Endereços", false, "Label | Address separated by ||"),
            new("SocialProfiles", "Social Profiles", "Redes Sociais", false, "Platform | HandleOrUrl separated by ||")
        ],
        AppDomainCategory.Calendar =>
        [
            new("CalendarName", "Calendar", "Agenda", false, "Calendar name"),
            new("Title", "Title", "Título", true, "Event title"),
            new("Description", "Description", "Descrição", false, "Event description"),
            new("Location", "Location", "Local", false, "Event location"),
            new("StartAtUtc", "Start (UTC)", "Início (UTC)", true, "ISO-8601 timestamp"),
            new("EndAtUtc", "End (UTC)", "Fim (UTC)", true, "ISO-8601 timestamp"),
            new("TimeZoneId", "Time Zone", "Fuso Horário", false, "TimeZone ID"),
            new("IsAllDay", "All Day", "Dia Inteiro", false, "true/false"),
            new("AllDayStartDate", "All-Day Start", "Início Dia Inteiro", false, "YYYY-MM-DD"),
            new("AllDayEndDate", "All-Day End", "Fim Dia Inteiro", false, "YYYY-MM-DD"),
            new("IsCancelled", "Cancelled", "Cancelado", false, "true/false")
        ],
        AppDomainCategory.Tasks =>
        [
            new("ListName", "Task List", "Lista", false, "Task list name"),
            new("Title", "Title", "Título", true, "Task title"),
            new("Notes", "Notes", "Notas", false, "Task notes"),
            new("DueDate", "Due Date", "Vencimento", false, "YYYY-MM-DD"),
            new("LocalReminderTime", "Reminder Time", "Horário Lembrete", false, "HH:mm"),
            new("IsStarred", "Starred", "Destacada", false, "true/false"),
            new("Recurrence", "Recurrence", "Repetição", false, "None/Daily/Weekly/Monthly/Yearly"),
            new("Subtasks", "Subtasks", "Subtarefas", false, "Title | true/false separated by ||"),
            new("IsCompleted", "Completed", "Concluída", false, "true/false"),
            new("CompletedAtUtc", "Completed At (UTC)", "Concluída Em (UTC)", false, "ISO-8601 timestamp")
        ],
        AppDomainCategory.Notes =>
        [
            new("GroupName", "Group", "Grupo", false, "Optional note group name"),
            new("Title", "Title", "Título", true, "Note title"),
            new("Body", "Body", "Conteúdo", false, "Note text"),
            new("SortOrder", "Sort Order", "Ordem", false, "Integer sort order"),
            new("ExcludeFromGoogleSync", "Keep Local Only", "Somente Local", false, "true/false")
        ],
        AppDomainCategory.Finance =>
        [
            new("AccountName", "Account", "Conta", true, "Payment account name"),
            new("Description", "Description", "Descrição", true, "Purchase description"),
            new("VendorName", "Vendor", "Fornecedor", false, "Vendor name"),
            new("TotalAmountCents", "Amount (Cents)", "Valor (Centavos)", true, "Integer amount in cents"),
            new("PurchaseDate", "Purchase Date", "Data da Compra", true, "YYYY-MM-DD"),
            new("Modality", "Modality", "Modalidade", false, "CashOrSingle/Installments/Recurring"),
            new("InstallmentCount", "Installments", "Parcelas", false, "Integer >= 1"),
            new("ExcludeFromGoogleSync", "Keep Local Only", "Somente Local", false, "true/false")
        ],
        AppDomainCategory.Subscriptions =>
        [
            new("ServiceName", "Service Name", "Serviço", true, "Subscription service name"),
            new("PaidBy", "Paid By", "Pago Por", false, "Payer name"),
            new("IsPaidBySelf", "Paid By Self", "Pago Por Mim", false, "true/false"),
            new("InformativeAmountCents", "Amount (Cents)", "Valor (Centavos)", false, "Integer amount in cents"),
            new("NextRenewalDate", "Next Renewal", "Próxima Renovação", true, "YYYY-MM-DD"),
            new("PeriodUnit", "Period Unit", "Unidade", false, "Days/Months/Years"),
            new("PeriodInterval", "Period Interval", "Intervalo", false, "Integer >= 1"),
            new("LeadDays", "Lead Days", "Antecedência", false, "Integer >= 0"),
            new("ReminderOffsetsDaysJson", "Reminder Offsets", "Lembretes", false, "JSON array e.g. [30,7,0]"),
            new("IsActive", "Active", "Ativa", false, "true/false"),
            new("ExcludeFromGoogleSync", "Keep Local Only", "Somente Local", false, "true/false"),
            new("History", "History", "Histórico", false, "YYYY-MM-DD | Content separated by ||")
        ],
        AppDomainCategory.Focus =>
        [
            new("TaskTitle", "Task Title", "Título da Tarefa", true, "Task title"),
            new("StartedAtUtc", "Started At (UTC)", "Início (UTC)", true, "ISO-8601 timestamp"),
            new("EndedAtUtc", "Ended At (UTC)", "Fim (UTC)", false, "ISO-8601 timestamp"),
            new("ElapsedTicks", "Elapsed Ticks", "Ticks Decorridos", true, "TimeSpan ticks"),
            new("IsAdjustment", "Adjustment", "Ajuste", false, "true/false"),
            new("ExcludeFromGoogleSync", "Keep Local Only", "Somente Local", false, "true/false")
        ],
        _ => []
    };

    public async Task<string> GenerateOfficialTemplateAsync(
        AppDomainCategory domain,
        DataExportFormat format,
        string outputDirectory,
        bool includeSampleRow = false,
        bool portugueseHeaders = false,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(outputDirectory);
        var schema = GetOfficialSchema(domain);
        var headers = schema.Select(f => portugueseHeaders ? f.LabelPtBr : f.Key).ToList();
        var rows = includeSampleRow ? new List<IReadOnlyList<string?>> { BuildSampleRow(domain) } : [];
        var domainSlug = domain.ToString().ToLowerInvariant();
        var suffix = includeSampleRow ? "sample" : "template";

        switch (format)
        {
            case DataExportFormat.Csv:
            {
                var path = Path.Combine(outputDirectory, $"{domainSlug}_{suffix}.csv");
                var content = CsvCodec.Write(headers, rows);
                await File.WriteAllTextAsync(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), cancellationToken);
                return path;
            }
            case DataExportFormat.Xlsx:
            {
                var path = Path.Combine(outputDirectory, $"{domainSlug}_{suffix}.xlsx");
                XlsxWorkbookCodec.WriteWorkbook(path, [new XlsxSheetData(domain.ToString(), headers, rows)]);
                return path;
            }
            case DataExportFormat.Json:
            {
                var path = Path.Combine(outputDirectory, $"{domainSlug}_{suffix}.json");
                var records = new JsonArray();
                if (includeSampleRow)
                {
                    var obj = new JsonObject();
                    var sample = BuildSampleRow(domain);
                    for (var i = 0; i < schema.Count && i < sample.Count; i++)
                        obj[schema[i].Key] = sample[i];
                    records.Add(obj);
                }

                var doc = new JsonObject
                {
                    ["formatVersion"] = 1,
                    ["domain"] = domain.ToString(),
                    ["owner"] = "template",
                    ["records"] = records
                };
                await File.WriteAllTextAsync(path, doc.ToJsonString(JsonWriteOptions), new UTF8Encoding(false), cancellationToken);
                return path;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, null);
        }
    }

    public async Task<BatchExportResult> ExportByOwnerAsync(
        MeridianDeskDbContext db,
        AppDomainCategory domain,
        DataExportFormat format,
        string outputDirectory,
        IReadOnlyCollection<Guid>? selectedIds = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(outputDirectory);
        var accountMap = await db.ConnectedAccounts.AsNoTracking()
            .ToDictionaryAsync(a => a.Id, a => a.Email, cancellationToken);

        var ownerFiles = new List<BatchOwnerExportFile>();
        var total = 0;

        var ownerIds = await CollectOwnerIdsAsync(db, domain, selectedIds, cancellationToken);
        foreach (var ownerId in ownerIds)
        {
            var ownerLabel = ownerId.HasValue && accountMap.TryGetValue(ownerId.Value, out var email)
                ? email
                : "Local";
            var ownerSlug = SanitizeFileNameSegment(ownerLabel);
            var sheets = await BuildOwnerSheetsAsync(db, domain, ownerId, selectedIds, cancellationToken);
            var recordCount = domain == AppDomainCategory.Finance
                ? sheets.Sum(s => s.Rows.Count)
                : sheets.FirstOrDefault()?.Rows.Count ?? 0;

            if (recordCount == 0)
                continue;

            var files = await WriteOwnerExportAsync(domain, ownerLabel, ownerSlug, format, outputDirectory, sheets, cancellationToken);
            ownerFiles.Add(new BatchOwnerExportFile(ownerId, ownerLabel, domain, format, files, recordCount));
            total += recordCount;
        }

        return new BatchExportResult(domain, format, ownerFiles, total);
    }

    /// <summary>
    /// Authenticates any .mdvault or .bkp file with password or recovery key in strictly read-only mode
    /// and exports the requested domain by owner without opening a session or mutating the vault file.
    /// </summary>
    public async Task<Result<BatchExportResult>> ExportFromVaultFileReadOnlyAsync(
        string vaultFilePath,
        string secret,
        bool isRecoveryKey,
        AppDomainCategory domain,
        DataExportFormat format,
        string outputDirectory,
        CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(vaultFilePath);
        if (!File.Exists(fullPath))
            return Result<BatchExportResult>.Fail("Vault file not found.");
        if (string.IsNullOrWhiteSpace(secret))
            return Result<BatchExportResult>.Fail("Credential is required.");

        var header = MdVaultHeader.TryRead(fullPath);
        if (header is null)
            return Result<BatchExportResult>.Fail("Invalid Meridian Desk vault or backup file.");

        byte[]? masterKey = null;
        try
        {
            masterKey = await Task.Run(
                () => isRecoveryKey
                    ? VaultCrypto.TryUnprotectWithRecoveryKey(header.ToVaultMetadata(), secret)
                    : VaultCrypto.TryUnprotectWithPassword(header.ToVaultMetadata(), secret),
                cancellationToken);

            if (masterKey is null)
                return Result<BatchExportResult>.Fail("Authentication failed for the selected vault file.");

            using (var verifyConn = SqlCipherConnectionFactory.OpenEncryptedConnection(fullPath, masterKey, readOnly: true, useMdVaultVfs: true))
            {
                VaultSchemaHelper.VerifyLowLevelDatabaseIntegrity(verifyConn);
            }

            using var readOnlyDb = SqlCipherConnectionFactory.CreateReadOnlyDbContext(fullPath, masterKey);
            var exported = await ExportByOwnerAsync(readOnlyDb, domain, format, outputDirectory, selectedIds: null, cancellationToken);
            return Result<BatchExportResult>.Ok(exported);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Result<BatchExportResult>.Fail(ex.Message);
        }
        finally
        {
            if (masterKey is not null)
                CryptographicOperations.ZeroMemory(masterKey);
            SqliteConnection.ClearAllPools();
        }
    }

    public async Task<BatchImportPreview> PreviewImportAsync(
        MeridianDeskDbContext db,
        AppDomainCategory domain,
        DataExportFormat format,
        IReadOnlyList<string> inputFilePaths,
        Guid? targetOwnerAccountId,
        IReadOnlyDictionary<string, string?>? columnMapping = null,
        CancellationToken cancellationToken = default)
    {
        var parsed = await ParseAndValidateImportAsync(db, domain, format, inputFilePaths, targetOwnerAccountId, columnMapping, cancellationToken);
        return new BatchImportPreview(
            domain,
            format,
            parsed.NewCount,
            parsed.UpdatedCount,
            parsed.DuplicateCount,
            parsed.Errors,
            parsed.DetectedColumns,
            GetOfficialSchema(domain));
    }

    public async Task<BatchImportResult> ApplyImportAsync(
        MeridianDeskDbContext db,
        AppDomainCategory domain,
        DataExportFormat format,
        IReadOnlyList<string> inputFilePaths,
        Guid? targetOwnerAccountId,
        IReadOnlyDictionary<string, string?>? columnMapping = null,
        bool skipDuplicates = true,
        CancellationToken cancellationToken = default)
    {
        var parsed = await ParseAndValidateImportAsync(db, domain, format, inputFilePaths, targetOwnerAccountId, columnMapping, cancellationToken);
        if (parsed.Errors.Count > 0)
            return new BatchImportResult(false, 0, 0, 0, parsed.Errors);

        var inserted = 0;
        var skipped = 0;
        var now = _time.GetUtcNow();

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        switch (domain)
        {
            case AppDomainCategory.Contacts:
                (inserted, skipped) = await ApplyContactsAsync(db, parsed.NormalizedTables, targetOwnerAccountId, skipDuplicates, now, cancellationToken);
                break;
            case AppDomainCategory.Calendar:
                (inserted, skipped) = await ApplyCalendarAsync(db, parsed.NormalizedTables, targetOwnerAccountId, skipDuplicates, now, cancellationToken);
                break;
            case AppDomainCategory.Tasks:
                (inserted, skipped) = await ApplyTasksAsync(db, parsed.NormalizedTables, targetOwnerAccountId, skipDuplicates, now, cancellationToken);
                break;
            case AppDomainCategory.Notes:
                (inserted, skipped) = await ApplyNotesAsync(db, parsed.NormalizedTables, targetOwnerAccountId, skipDuplicates, now, cancellationToken);
                break;
            case AppDomainCategory.Finance:
                (inserted, skipped) = await ApplyFinanceAsync(db, parsed.NormalizedTables, targetOwnerAccountId, skipDuplicates, now, cancellationToken);
                break;
            case AppDomainCategory.Subscriptions:
                (inserted, skipped) = await ApplySubscriptionsAsync(db, parsed.NormalizedTables, targetOwnerAccountId, skipDuplicates, now, cancellationToken);
                break;
            case AppDomainCategory.Focus:
                (inserted, skipped) = await ApplyFocusAsync(db, parsed.NormalizedTables, targetOwnerAccountId, skipDuplicates, now, cancellationToken);
                break;
        }

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return new BatchImportResult(true, inserted, 0, skipped, []);
    }

    private async Task<List<Guid?>> CollectOwnerIdsAsync(
        MeridianDeskDbContext db,
        AppDomainCategory domain,
        IReadOnlyCollection<Guid>? selectedIds,
        CancellationToken cancellationToken)
    {
        List<Guid?> raw = domain switch
        {
            AppDomainCategory.Contacts => await db.People.AsNoTracking()
                .Where(p => selectedIds == null || selectedIds.Contains(p.Id))
                .Select(p => p.OwnerAccountId).Distinct().ToListAsync(cancellationToken),
            AppDomainCategory.Calendar => await db.ScheduleEvents.AsNoTracking()
                .Where(e => selectedIds == null || selectedIds.Contains(e.Id))
                .Select(e => e.OwnerAccountId).Distinct().ToListAsync(cancellationToken),
            AppDomainCategory.Tasks => await db.TodoTasks.AsNoTracking()
                .Where(t => selectedIds == null || selectedIds.Contains(t.Id))
                .Select(t => t.OwnerAccountId).Distinct().ToListAsync(cancellationToken),
            AppDomainCategory.Notes => await db.Notes.AsNoTracking()
                .Where(n => selectedIds == null || selectedIds.Contains(n.Id))
                .Select(n => n.OwnerAccountId).Distinct().ToListAsync(cancellationToken),
            AppDomainCategory.Finance => (await db.PaymentAccounts.AsNoTracking().Select(x => x.OwnerAccountId).Distinct().ToListAsync(cancellationToken))
                .Concat(await db.Purchases.AsNoTracking().Where(p => selectedIds == null || selectedIds.Contains(p.Id)).Select(x => x.OwnerAccountId).Distinct().ToListAsync(cancellationToken))
                .Concat(await db.BalanceSnapshots.AsNoTracking().Select(x => x.OwnerAccountId).Distinct().ToListAsync(cancellationToken))
                .Concat(await db.ExpectedIncomes.AsNoTracking().Select(x => x.OwnerAccountId).Distinct().ToListAsync(cancellationToken))
                .Distinct().ToList(),
            AppDomainCategory.Subscriptions => await db.Subscriptions.AsNoTracking()
                .Where(s => selectedIds == null || selectedIds.Contains(s.Id))
                .Select(s => s.OwnerAccountId).Distinct().ToListAsync(cancellationToken),
            AppDomainCategory.Focus => await db.FocusTimeSegments.AsNoTracking()
                .Where(f => selectedIds == null || selectedIds.Contains(f.Id))
                .Select(f => f.OwnerAccountId).Distinct().ToListAsync(cancellationToken),
            _ => []
        };

        return raw.OrderBy(id => id.HasValue ? 1 : 0).ThenBy(id => id).ToList();
    }

    private async Task<List<XlsxSheetData>> BuildOwnerSheetsAsync(
        MeridianDeskDbContext db,
        AppDomainCategory domain,
        Guid? ownerId,
        IReadOnlyCollection<Guid>? selectedIds,
        CancellationToken cancellationToken)
    {
        switch (domain)
        {
            case AppDomainCategory.Contacts:
            {
                var people = await db.People.AsNoTracking()
                    .Include(p => p.Phones)
                    .Include(p => p.Emails)
                    .Include(p => p.Addresses)
                    .Include(p => p.SocialProfiles)
                    .Where(p => p.OwnerAccountId == ownerId && (selectedIds == null || selectedIds.Contains(p.Id)))
                    .OrderBy(p => p.FullName)
                    .ToListAsync(cancellationToken);

                var headers = GetOfficialSchema(domain).Select(f => f.Key).ToList();
                var rows = people.Select(p => (IReadOnlyList<string?>)
                [
                    p.FullName,
                    p.Nickname ?? string.Empty,
                    FormatBirthday(p.BirthdayYear, p.BirthdayMonth, p.BirthdayDay),
                    FormatBool(p.MuteBirthdays),
                    FormatBool(p.ExcludeFromGoogleSync),
                    p.Notes ?? string.Empty,
                    string.Join(ItemSeparator, p.Phones.Select(ph => $"{ph.Label}{PartSeparator}{ph.RawNumber}{PartSeparator}{FormatBool(ph.IsWhatsApp)}")),
                    string.Join(ItemSeparator, p.Emails.Select(em => $"{em.Label}{PartSeparator}{em.Email}")),
                    string.Join(ItemSeparator, p.Addresses.Select(ad => $"{ad.Label}{PartSeparator}{ad.AddressText}")),
                    string.Join(ItemSeparator, p.SocialProfiles.Select(sp => $"{sp.Platform}{PartSeparator}{sp.HandleOrUrl}"))
                ]).ToList();
                return [new XlsxSheetData("Contacts", headers, rows)];
            }

            case AppDomainCategory.Calendar:
            {
                var calendars = await db.CalendarSources.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Name, cancellationToken);
                var events = (await db.ScheduleEvents.AsNoTracking()
                    .Where(e => e.OwnerAccountId == ownerId && (selectedIds == null || selectedIds.Contains(e.Id)))
                    .ToListAsync(cancellationToken))
                    .OrderBy(e => e.StartAtUtc)
                    .ToList();

                var headers = GetOfficialSchema(domain).Select(f => f.Key).ToList();
                var rows = events.Select(e => (IReadOnlyList<string?>)
                [
                    e.CalendarSourceId.HasValue && calendars.TryGetValue(e.CalendarSourceId.Value, out var calName) ? calName : string.Empty,
                    e.Title,
                    e.Description ?? string.Empty,
                    e.Location ?? string.Empty,
                    e.StartAtUtc.ToString("O", CultureInfo.InvariantCulture),
                    e.EndAtUtc.ToString("O", CultureInfo.InvariantCulture),
                    e.TimeZoneId,
                    FormatBool(e.IsAllDay),
                    e.AllDayStartDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty,
                    e.AllDayEndDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty,
                    FormatBool(e.IsCancelled)
                ]).ToList();
                return [new XlsxSheetData("Events", headers, rows)];
            }

            case AppDomainCategory.Tasks:
            {
                var tasks = await db.TodoTasks.AsNoTracking()
                    .Where(t => t.OwnerAccountId == ownerId && (selectedIds == null || selectedIds.Contains(t.Id)))
                    .OrderBy(t => t.Title)
                    .ToListAsync(cancellationToken);

                var headers = GetOfficialSchema(domain).Select(f => f.Key).ToList();
                var rows = tasks.Select(t => (IReadOnlyList<string?>)
                [
                    t.ListName,
                    t.Title,
                    t.Notes ?? string.Empty,
                    t.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty,
                    t.LocalReminderTime?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? string.Empty,
                    FormatBool(t.IsStarred),
                    t.Recurrence.ToString(),
                    string.Join(ItemSeparator, TodoTaskHelper.ParseSubtasks(t.SubtasksJson).Select(s => $"{s.Title}{PartSeparator}{FormatBool(s.IsDone)}")),
                    FormatBool(t.IsCompleted),
                    t.CompletedAtUtc?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty
                ]).ToList();
                return [new XlsxSheetData("Tasks", headers, rows)];
            }

            case AppDomainCategory.Notes:
            {
                var groups = await db.NoteGroups.AsNoTracking().ToDictionaryAsync(g => g.Id, g => g.Name, cancellationToken);
                var notes = await db.Notes.AsNoTracking()
                    .Where(n => n.OwnerAccountId == ownerId && (selectedIds == null || selectedIds.Contains(n.Id)))
                    .OrderBy(n => n.SortOrder).ThenBy(n => n.Title)
                    .ToListAsync(cancellationToken);

                var headers = GetOfficialSchema(domain).Select(f => f.Key).ToList();
                var rows = notes.Select(n => (IReadOnlyList<string?>)
                [
                    n.GroupId.HasValue && groups.TryGetValue(n.GroupId.Value, out var groupName) ? groupName : string.Empty,
                    n.Title,
                    n.Body,
                    n.SortOrder.ToString(CultureInfo.InvariantCulture),
                    FormatBool(n.ExcludeFromGoogleSync)
                ]).ToList();
                return [new XlsxSheetData("Notes", headers, rows)];
            }

            case AppDomainCategory.Finance:
            {
                var accounts = await db.PaymentAccounts.AsNoTracking()
                    .Where(a => a.OwnerAccountId == ownerId)
                    .OrderBy(a => a.Name)
                    .ToListAsync(cancellationToken);
                var accountNameById = accounts.ToDictionary(a => a.Id, a => a.Name);

                var purchases = await db.Purchases.AsNoTracking()
                    .Where(p => p.OwnerAccountId == ownerId && (selectedIds == null || selectedIds.Contains(p.Id)))
                    .OrderBy(p => p.PurchaseDate).ThenBy(p => p.Description)
                    .ToListAsync(cancellationToken);
                var purchaseDescById = purchases.ToDictionary(p => p.Id, p => p.Description);

                var obligations = await db.FinancialObligations.AsNoTracking()
                    .Where(o => o.OwnerAccountId == ownerId && (selectedIds == null || selectedIds.Contains(o.PurchaseId)))
                    .OrderBy(o => o.DueDate).ThenBy(o => o.Description)
                    .ToListAsync(cancellationToken);
                var obligationDescById = obligations.ToDictionary(o => o.Id, o => o.Description);

                var balances = await db.BalanceSnapshots.AsNoTracking()
                    .Where(b => b.OwnerAccountId == ownerId)
                    .OrderBy(b => b.AsOfDate)
                    .ToListAsync(cancellationToken);

                var incomes = await db.ExpectedIncomes.AsNoTracking()
                    .Where(i => i.OwnerAccountId == ownerId)
                    .OrderBy(i => i.ExpectedDate)
                    .ToListAsync(cancellationToken);
                var incomeDescById = incomes.ToDictionary(i => i.Id, i => i.Description);

                var settlements = await db.SettlementEntries.AsNoTracking()
                    .Where(s => s.OwnerAccountId == ownerId)
                    .OrderBy(s => s.SettledDate)
                    .ToListAsync(cancellationToken);

                var sheets = new List<XlsxSheetData>
                {
                    new("Accounts",
                        ["Name", "Kind", "DueDayOfMonth", "ClosingRuleKind", "ClosingDayOrOffset", "ClosingDayBehavior"],
                        accounts.Select(a => (IReadOnlyList<string?>)
                        [
                            a.Name,
                            a.Kind.ToString(),
                            a.DueDayOfMonth.ToString(CultureInfo.InvariantCulture),
                            a.ClosingRuleKind.ToString(),
                            a.ClosingDayOrOffset.ToString(CultureInfo.InvariantCulture),
                            a.ClosingDayBehavior.ToString()
                        ]).ToList()),
                    new("Purchases",
                        GetOfficialSchema(AppDomainCategory.Finance).Select(f => f.Key).ToList(),
                        purchases.Select(p => (IReadOnlyList<string?>)
                        [
                            accountNameById.TryGetValue(p.PaymentAccountId, out var accName) ? accName : string.Empty,
                            p.Description,
                            p.VendorName ?? string.Empty,
                            p.TotalAmountCents.ToString(CultureInfo.InvariantCulture),
                            p.PurchaseDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                            p.Modality.ToString(),
                            p.InstallmentCount.ToString(CultureInfo.InvariantCulture),
                            FormatBool(p.ExcludeFromGoogleSync)
                        ]).ToList()),
                    new("Obligations",
                        ["AccountName", "PurchaseDescription", "Description", "VendorName", "InstallmentNumber", "TotalInstallments", "DueDate", "InvoiceReferenceMonth", "AmountCents", "PaidAmountCents", "IsCancelled"],
                        obligations.Select(o => (IReadOnlyList<string?>)
                        [
                            accountNameById.TryGetValue(o.PaymentAccountId, out var accName) ? accName : string.Empty,
                            purchaseDescById.TryGetValue(o.PurchaseId, out var purDesc) ? purDesc : o.Description,
                            o.Description,
                            o.VendorName ?? string.Empty,
                            o.InstallmentNumber.ToString(CultureInfo.InvariantCulture),
                            o.TotalInstallments.ToString(CultureInfo.InvariantCulture),
                            o.DueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                            o.InvoiceReferenceMonth.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                            o.AmountCents.ToString(CultureInfo.InvariantCulture),
                            o.PaidAmountCents.ToString(CultureInfo.InvariantCulture),
                            FormatBool(o.IsCancelled)
                        ]).ToList()),
                    new("Balances",
                        ["AsOfDate", "AmountCents", "Note"],
                        balances.Select(b => (IReadOnlyList<string?>)
                        [
                            b.AsOfDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                            b.AmountCents.ToString(CultureInfo.InvariantCulture),
                            b.Note
                        ]).ToList()),
                    new("Incomes",
                        ["Description", "ExpectedDate", "AmountCents", "ReceivedAmountCents", "IsCancelled"],
                        incomes.Select(i => (IReadOnlyList<string?>)
                        [
                            i.Description,
                            i.ExpectedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                            i.AmountCents.ToString(CultureInfo.InvariantCulture),
                            i.ReceivedAmountCents.ToString(CultureInfo.InvariantCulture),
                            FormatBool(i.IsCancelled)
                        ]).ToList()),
                    new("Settlements",
                        ["Kind", "TargetDescription", "SettledDate", "AmountCents", "Note"],
                        settlements.Select(s => (IReadOnlyList<string?>)
                        [
                            s.Kind.ToString(),
                            s.FinancialObligationId.HasValue && obligationDescById.TryGetValue(s.FinancialObligationId.Value, out var od)
                                ? od
                                : (s.ExpectedIncomeId.HasValue && incomeDescById.TryGetValue(s.ExpectedIncomeId.Value, out var id) ? id : string.Empty),
                            s.SettledDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                            s.AmountCents.ToString(CultureInfo.InvariantCulture),
                            s.Note ?? string.Empty
                        ]).ToList())
                };
                return sheets;
            }

            case AppDomainCategory.Subscriptions:
            {
                var subs = await db.Subscriptions.AsNoTracking()
                    .Include(s => s.History)
                    .Where(s => s.OwnerAccountId == ownerId && (selectedIds == null || selectedIds.Contains(s.Id)))
                    .OrderBy(s => s.ServiceName)
                    .ToListAsync(cancellationToken);

                var headers = GetOfficialSchema(domain).Select(f => f.Key).ToList();
                var rows = subs.Select(s => (IReadOnlyList<string?>)
                [
                    s.ServiceName,
                    s.PaidBy,
                    FormatBool(s.IsPaidBySelf),
                    s.InformativeAmountCents.ToString(CultureInfo.InvariantCulture),
                    s.NextRenewalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    s.PeriodUnit.ToString(),
                    s.PeriodInterval.ToString(CultureInfo.InvariantCulture),
                    s.LeadDays.ToString(CultureInfo.InvariantCulture),
                    s.ReminderOffsetsDaysJson,
                    FormatBool(s.IsActive),
                    FormatBool(s.ExcludeFromGoogleSync),
                    string.Join(ItemSeparator, s.History.OrderBy(h => h.EntryDate).Select(h => $"{h.EntryDate:yyyy-MM-dd}{PartSeparator}{h.Content}"))
                ]).ToList();
                return [new XlsxSheetData("Subscriptions", headers, rows)];
            }

            case AppDomainCategory.Focus:
            {
                var segments = (await db.FocusTimeSegments.AsNoTracking()
                    .Where(f => f.OwnerAccountId == ownerId && (selectedIds == null || selectedIds.Contains(f.Id)))
                    .ToListAsync(cancellationToken))
                    .OrderBy(f => f.StartedAtUtc)
                    .ToList();

                var headers = GetOfficialSchema(domain).Select(f => f.Key).ToList();
                var rows = segments.Select(f => (IReadOnlyList<string?>)
                [
                    f.TaskTitle,
                    f.StartedAtUtc.ToString("O", CultureInfo.InvariantCulture),
                    f.EndedAtUtc?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
                    f.ElapsedTicks.ToString(CultureInfo.InvariantCulture),
                    FormatBool(f.IsAdjustment),
                    FormatBool(f.ExcludeFromGoogleSync)
                ]).ToList();
                return [new XlsxSheetData("FocusSegments", headers, rows)];
            }

            default:
                return [];
        }
    }

    private static async Task<IReadOnlyList<string>> WriteOwnerExportAsync(
        AppDomainCategory domain,
        string ownerLabel,
        string ownerSlug,
        DataExportFormat format,
        string outputDirectory,
        List<XlsxSheetData> sheets,
        CancellationToken cancellationToken)
    {
        var domainSlug = domain.ToString().ToLowerInvariant();
        var written = new List<string>();

        switch (format)
        {
            case DataExportFormat.Csv:
                if (sheets.Count == 1)
                {
                    var path = Path.Combine(outputDirectory, $"{domainSlug}_{ownerSlug}.csv");
                    var csv = CsvCodec.Write(sheets[0].Headers, sheets[0].Rows);
                    await File.WriteAllTextAsync(path, csv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), cancellationToken);
                    written.Add(path);
                }
                else
                {
                    foreach (var sheet in sheets)
                    {
                        if (sheet.Rows.Count == 0)
                            continue;
                        var path = Path.Combine(outputDirectory, $"{domainSlug}_{ownerSlug}_{sheet.Name.ToLowerInvariant()}.csv");
                        var csv = CsvCodec.Write(sheet.Headers, sheet.Rows);
                        await File.WriteAllTextAsync(path, csv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), cancellationToken);
                        written.Add(path);
                    }
                }
                break;

            case DataExportFormat.Xlsx:
            {
                var path = Path.Combine(outputDirectory, $"{domainSlug}_{ownerSlug}.xlsx");
                XlsxWorkbookCodec.WriteWorkbook(path, sheets);
                written.Add(path);
                break;
            }

            case DataExportFormat.Json:
            {
                var path = Path.Combine(outputDirectory, $"{domainSlug}_{ownerSlug}.json");
                var root = new JsonObject
                {
                    ["formatVersion"] = 1,
                    ["domain"] = domain.ToString(),
                    ["owner"] = ownerLabel
                };

                if (sheets.Count == 1)
                {
                    root["records"] = SheetToJsonArray(sheets[0]);
                }
                else
                {
                    var tables = new JsonObject();
                    foreach (var sheet in sheets)
                        tables[sheet.Name] = SheetToJsonArray(sheet);
                    root["tables"] = tables;
                }

                await File.WriteAllTextAsync(path, root.ToJsonString(JsonWriteOptions), new UTF8Encoding(false), cancellationToken);
                written.Add(path);
                break;
            }
        }

        return written;
    }

    private static JsonArray SheetToJsonArray(XlsxSheetData sheet)
    {
        var arr = new JsonArray();
        foreach (var row in sheet.Rows)
        {
            var obj = new JsonObject();
            for (var i = 0; i < sheet.Headers.Count; i++)
                obj[sheet.Headers[i]] = i < row.Count ? row[i] ?? string.Empty : string.Empty;
            arr.Add(obj);
        }
        return arr;
    }

    private sealed record ParsedImportData(
        Dictionary<string, List<Dictionary<string, string>>> NormalizedTables,
        List<BatchImportError> Errors,
        List<string> DetectedColumns,
        int NewCount,
        int UpdatedCount,
        int DuplicateCount);

    private async Task<ParsedImportData> ParseAndValidateImportAsync(
        MeridianDeskDbContext db,
        AppDomainCategory domain,
        DataExportFormat format,
        IReadOnlyList<string> inputFilePaths,
        Guid? targetOwnerAccountId,
        IReadOnlyDictionary<string, string?>? columnMapping,
        CancellationToken cancellationToken)
    {
        var errors = new List<BatchImportError>();
        var detectedColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalizedTables = new Dictionary<string, List<Dictionary<string, string>>>(StringComparer.OrdinalIgnoreCase);

        var headerResolver = BuildHeaderResolver(domain, columnMapping);

        foreach (var filePath in inputFilePaths)
        {
            var fileName = Path.GetFileName(filePath);
            if (!File.Exists(filePath))
            {
                errors.Add(new BatchImportError(fileName, string.Empty, 0, string.Empty, "File not found."));
                continue;
            }

            List<(string SheetName, IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<string?>> Rows)> rawTables = [];
            try
            {
                switch (format)
                {
                    case DataExportFormat.Csv:
                    {
                        var text = await File.ReadAllTextAsync(filePath, cancellationToken);
                        var (headers, rows) = CsvCodec.Read(text);
                        var inferredTable = InferCsvTableName(domain, fileName, headers);
                        rawTables.Add((inferredTable, headers, rows.Select(r => (IReadOnlyList<string?>)r.Select(v => (string?)v).ToList()).ToList()));
                        break;
                    }
                    case DataExportFormat.Xlsx:
                    {
                        var sheets = XlsxWorkbookCodec.ReadWorkbook(filePath);
                        foreach (var s in sheets)
                            rawTables.Add((s.Name, s.Headers, s.Rows));
                        break;
                    }
                    case DataExportFormat.Json:
                    {
                        var text = await File.ReadAllTextAsync(filePath, cancellationToken);
                        var node = JsonNode.Parse(text)?.AsObject();
                        if (node is null)
                        {
                            errors.Add(new BatchImportError(fileName, string.Empty, 1, string.Empty, "Invalid JSON root object."));
                            continue;
                        }

                        if (node["tables"] is JsonObject tablesObj)
                        {
                            foreach (var prop in tablesObj)
                            {
                                if (prop.Value is JsonArray arr)
                                    rawTables.Add(JsonArrayToTable(prop.Key, arr));
                            }
                        }
                        else if (node["records"] is JsonArray recordsArr)
                        {
                            rawTables.Add(JsonArrayToTable(domain.ToString(), recordsArr));
                        }
                        else
                        {
                            errors.Add(new BatchImportError(fileName, string.Empty, 1, string.Empty, "JSON must contain a 'records' array or 'tables' object."));
                        }
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                errors.Add(new BatchImportError(fileName, string.Empty, 0, string.Empty, ex.Message));
                continue;
            }

            foreach (var (sheetName, headers, rows) in rawTables)
            {
                foreach (var h in headers)
                {
                    if (!string.IsNullOrWhiteSpace(h))
                        detectedColumns.Add(h);
                }

                if (!normalizedTables.TryGetValue(sheetName, out var list))
                {
                    list = [];
                    normalizedTables[sheetName] = list;
                }

                for (var r = 0; r < rows.Count; r++)
                {
                    var rowNumber = r + 2; // 1-based header row + 1-based data row
                    var row = rows[r];
                    var mapped = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (var c = 0; c < headers.Count; c++)
                    {
                        var sourceHeader = headers[c];
                        if (string.IsNullOrWhiteSpace(sourceHeader))
                            continue;

                        var canonical = ResolveHeader(sourceHeader, headerResolver, columnMapping);
                        if (canonical is null)
                            continue;

                        var value = c < row.Count ? (row[c] ?? string.Empty) : string.Empty;
                        mapped[canonical] = value;
                    }

                    ValidateRow(domain, sheetName, fileName, rowNumber, mapped, errors);
                    list.Add(mapped);
                }
            }
        }

        var (newCount, dupCount) = await CountDuplicatesAsync(db, domain, normalizedTables, targetOwnerAccountId, cancellationToken);
        return new ParsedImportData(normalizedTables, errors, detectedColumns.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList(), newCount, 0, dupCount);
    }

    private static (string SheetName, IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<string?>> Rows) JsonArrayToTable(
        string sheetName,
        JsonArray arr)
    {
        var headers = new List<string>();
        var headerSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var objects = new List<JsonObject>();
        foreach (var item in arr)
        {
            if (item is not JsonObject obj)
                continue;
            objects.Add(obj);
            foreach (var prop in obj)
            {
                if (headerSet.Add(prop.Key))
                    headers.Add(prop.Key);
            }
        }

        var rows = new List<IReadOnlyList<string?>>(objects.Count);
        foreach (var obj in objects)
        {
            var r = new List<string?>(headers.Count);
            foreach (var h in headers)
            {
                r.Add(obj[h]?.ToString() ?? string.Empty);
            }
            rows.Add(r);
        }

        return (sheetName, headers, rows);
    }

    private Dictionary<string, string> BuildHeaderResolver(
        AppDomainCategory domain,
        IReadOnlyDictionary<string, string?>? columnMapping)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in GetOfficialSchema(domain))
        {
            map[spec.Key] = spec.Key;
            map[spec.LabelEn] = spec.Key;
            map[spec.LabelPtBr] = spec.Key;
        }

        // Secondary Finance sheet columns
        if (domain == AppDomainCategory.Finance)
        {
            foreach (var key in new[]
            {
                "Name", "Kind", "DueDayOfMonth", "ClosingRuleKind", "ClosingDayOrOffset", "ClosingDayBehavior",
                "PurchaseDescription", "InstallmentNumber", "TotalInstallments", "DueDate", "InvoiceReferenceMonth",
                "AmountCents", "PaidAmountCents", "IsCancelled", "AsOfDate", "Note", "ExpectedDate",
                "ReceivedAmountCents", "TargetDescription", "SettledDate"
            })
            {
                map[key] = key;
            }
        }

        if (columnMapping is not null)
        {
            foreach (var (src, dst) in columnMapping)
            {
                if (!string.IsNullOrWhiteSpace(dst))
                    map[src.Trim()] = dst.Trim();
            }
        }

        return map;
    }

    private static string? ResolveHeader(
        string sourceHeader,
        IReadOnlyDictionary<string, string> resolver,
        IReadOnlyDictionary<string, string?>? explicitMapping)
    {
        var key = sourceHeader.Trim();
        if (explicitMapping is not null && explicitMapping.TryGetValue(key, out var explicitTarget))
            return string.IsNullOrWhiteSpace(explicitTarget) ? null : explicitTarget.Trim();

        return resolver.TryGetValue(key, out var resolved) ? resolved : key;
    }

    private static string InferCsvTableName(AppDomainCategory domain, string fileName, IReadOnlyList<string> headers)
    {
        if (domain != AppDomainCategory.Finance)
            return domain.ToString();

        var lower = fileName.ToLowerInvariant();
        if (lower.Contains("_accounts")) return "Accounts";
        if (lower.Contains("_obligations")) return "Obligations";
        if (lower.Contains("_balances")) return "Balances";
        if (lower.Contains("_incomes")) return "Incomes";
        if (lower.Contains("_settlements")) return "Settlements";
        if (lower.Contains("_purchases")) return "Purchases";

        var set = headers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (set.Contains("DueDayOfMonth")) return "Accounts";
        if (set.Contains("AsOfDate")) return "Balances";
        if (set.Contains("ExpectedDate")) return "Incomes";
        if (set.Contains("SettledDate")) return "Settlements";
        if (set.Contains("InstallmentNumber")) return "Obligations";
        return "Purchases";
    }

    private static void ValidateRow(
        AppDomainCategory domain,
        string sheetName,
        string fileName,
        int rowNumber,
        Dictionary<string, string> row,
        List<BatchImportError> errors)
    {
        string Get(string k) => row.TryGetValue(k, out var v) ? v.Trim() : string.Empty;

        switch (domain)
        {
            case AppDomainCategory.Contacts:
                if (string.IsNullOrWhiteSpace(Get("FullName")))
                    errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "FullName", "FullName is required."));
                break;

            case AppDomainCategory.Calendar:
                if (string.IsNullOrWhiteSpace(Get("Title")))
                    errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "Title", "Title is required."));
                if (!DateTimeOffset.TryParse(Get("StartAtUtc"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
                    errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "StartAtUtc", "Invalid ISO-8601 StartAtUtc."));
                if (!DateTimeOffset.TryParse(Get("EndAtUtc"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
                    errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "EndAtUtc", "Invalid ISO-8601 EndAtUtc."));
                break;

            case AppDomainCategory.Tasks:
                if (string.IsNullOrWhiteSpace(Get("Title")))
                    errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "Title", "Title is required."));
                var due = Get("DueDate");
                if (!string.IsNullOrWhiteSpace(due) && !DateOnly.TryParse(due, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "DueDate", "Invalid DueDate (expected YYYY-MM-DD)."));
                break;

            case AppDomainCategory.Notes:
                if (string.IsNullOrWhiteSpace(Get("Title")))
                    errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "Title", "Title is required."));
                break;

            case AppDomainCategory.Finance:
                if (sheetName.Equals("Accounts", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(Get("Name")))
                        errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "Name", "Account Name is required."));
                }
                else if (sheetName.Equals("Balances", StringComparison.OrdinalIgnoreCase))
                {
                    if (!DateOnly.TryParse(Get("AsOfDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                        errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "AsOfDate", "Invalid AsOfDate."));
                    if (!long.TryParse(Get("AmountCents"), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                        errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "AmountCents", "Invalid AmountCents."));
                }
                else if (sheetName.Equals("Incomes", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(Get("Description")))
                        errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "Description", "Description is required."));
                    if (!DateOnly.TryParse(Get("ExpectedDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                        errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "ExpectedDate", "Invalid ExpectedDate."));
                    if (!long.TryParse(Get("AmountCents"), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                        errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "AmountCents", "Invalid AmountCents."));
                }
                else if (sheetName.Equals("Obligations", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(Get("Description")))
                        errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "Description", "Description is required."));
                    if (!DateOnly.TryParse(Get("DueDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                        errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "DueDate", "Invalid DueDate."));
                }
                else if (sheetName.Equals("Settlements", StringComparison.OrdinalIgnoreCase))
                {
                    if (!DateOnly.TryParse(Get("SettledDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                        errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "SettledDate", "Invalid SettledDate."));
                    if (!long.TryParse(Get("AmountCents"), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                        errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "AmountCents", "Invalid AmountCents."));
                }
                else // Purchases
                {
                    if (string.IsNullOrWhiteSpace(Get("Description")))
                        errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "Description", "Description is required."));
                    if (!long.TryParse(Get("TotalAmountCents"), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                        errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "TotalAmountCents", "Invalid TotalAmountCents."));
                    if (!DateOnly.TryParse(Get("PurchaseDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                        errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "PurchaseDate", "Invalid PurchaseDate."));
                }
                break;

            case AppDomainCategory.Subscriptions:
                if (string.IsNullOrWhiteSpace(Get("ServiceName")))
                    errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "ServiceName", "ServiceName is required."));
                if (!DateOnly.TryParse(Get("NextRenewalDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "NextRenewalDate", "Invalid NextRenewalDate."));
                break;

            case AppDomainCategory.Focus:
                if (string.IsNullOrWhiteSpace(Get("TaskTitle")))
                    errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "TaskTitle", "TaskTitle is required."));
                if (!DateTimeOffset.TryParse(Get("StartedAtUtc"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
                    errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "StartedAtUtc", "Invalid StartedAtUtc."));
                if (!long.TryParse(Get("ElapsedTicks"), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    errors.Add(new BatchImportError(fileName, sheetName, rowNumber, "ElapsedTicks", "Invalid ElapsedTicks."));
                break;
        }
    }

    private static async Task<(int NewCount, int DuplicateCount)> CountDuplicatesAsync(
        MeridianDeskDbContext db,
        AppDomainCategory domain,
        Dictionary<string, List<Dictionary<string, string>>> tables,
        Guid? targetOwnerAccountId,
        CancellationToken cancellationToken)
    {
        var newCount = 0;
        var dupCount = 0;

        static string G(Dictionary<string, string> r, string k) => r.TryGetValue(k, out var v) ? v.Trim() : string.Empty;

        switch (domain)
        {
            case AppDomainCategory.Contacts:
            {
                var existing = (await db.People.AsNoTracking()
                    .Where(p => p.OwnerAccountId == targetOwnerAccountId)
                    .Select(p => p.FullName)
                    .ToListAsync(cancellationToken)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var row in tables.Values.SelectMany(v => v))
                {
                    if (existing.Contains(G(row, "FullName"))) dupCount++;
                    else newCount++;
                }
                break;
            }
            case AppDomainCategory.Calendar:
            {
                var existing = (await db.ScheduleEvents.AsNoTracking()
                    .Where(e => e.OwnerAccountId == targetOwnerAccountId)
                    .Select(e => e.Title + "|" + e.StartAtUtc.ToString("O"))
                    .ToListAsync(cancellationToken)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var row in tables.Values.SelectMany(v => v))
                {
                    var key = G(row, "Title") + "|" + (DateTimeOffset.TryParse(G(row, "StartAtUtc"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt) ? dt.ToString("O") : G(row, "StartAtUtc"));
                    if (existing.Contains(key)) dupCount++;
                    else newCount++;
                }
                break;
            }
            case AppDomainCategory.Tasks:
            {
                var existing = (await db.TodoTasks.AsNoTracking()
                    .Where(t => t.OwnerAccountId == targetOwnerAccountId)
                    .Select(t => t.ListName + "|" + t.Title)
                    .ToListAsync(cancellationToken)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var row in tables.Values.SelectMany(v => v))
                {
                    var listName = string.IsNullOrWhiteSpace(G(row, "ListName")) ? MeridianDesk.Core.Resources.Strings.Core_MyTasks : G(row, "ListName");
                    if (existing.Contains(listName + "|" + G(row, "Title"))) dupCount++;
                    else newCount++;
                }
                break;
            }
            case AppDomainCategory.Notes:
            {
                var existing = (await db.Notes.AsNoTracking()
                    .Where(n => n.OwnerAccountId == targetOwnerAccountId)
                    .Select(n => n.Title + "|" + n.Body)
                    .ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
                foreach (var row in tables.Values.SelectMany(v => v))
                {
                    var body = row.TryGetValue("Body", out var b) ? b : string.Empty;
                    if (existing.Contains(G(row, "Title") + "|" + body)) dupCount++;
                    else newCount++;
                }
                break;
            }
            case AppDomainCategory.Finance:
            {
                var existingPurchases = (await db.Purchases.AsNoTracking()
                    .Where(p => p.OwnerAccountId == targetOwnerAccountId)
                    .Select(p => p.Description + "|" + p.PurchaseDate.ToString("yyyy-MM-dd") + "|" + p.TotalAmountCents)
                    .ToListAsync(cancellationToken)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var (name, rows) in tables)
                {
                    if (name.Equals("Purchases", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var row in rows)
                        {
                            var key = $"{G(row, "Description")}|{G(row, "PurchaseDate")}|{G(row, "TotalAmountCents")}";
                            if (existingPurchases.Contains(key)) dupCount++;
                            else newCount++;
                        }
                    }
                    else
                    {
                        newCount += rows.Count;
                    }
                }
                break;
            }
            case AppDomainCategory.Subscriptions:
            {
                var existing = (await db.Subscriptions.AsNoTracking()
                    .Where(s => s.OwnerAccountId == targetOwnerAccountId)
                    .Select(s => s.ServiceName)
                    .ToListAsync(cancellationToken)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var row in tables.Values.SelectMany(v => v))
                {
                    if (existing.Contains(G(row, "ServiceName"))) dupCount++;
                    else newCount++;
                }
                break;
            }
            case AppDomainCategory.Focus:
            {
                var existing = (await db.FocusTimeSegments.AsNoTracking()
                    .Where(f => f.OwnerAccountId == targetOwnerAccountId)
                    .Select(f => f.TaskTitle + "|" + f.StartedAtUtc.ToString("O") + "|" + f.ElapsedTicks)
                    .ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
                foreach (var row in tables.Values.SelectMany(v => v))
                {
                    var key = $"{G(row, "TaskTitle")}|{(DateTimeOffset.TryParse(G(row, "StartedAtUtc"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt) ? dt.ToString("O") : G(row, "StartedAtUtc"))}|{G(row, "ElapsedTicks")}";
                    if (existing.Contains(key)) dupCount++;
                    else newCount++;
                }
                break;
            }
        }

        return (newCount, dupCount);
    }

    private static async Task<(int Inserted, int Skipped)> ApplyContactsAsync(
        MeridianDeskDbContext db,
        Dictionary<string, List<Dictionary<string, string>>> tables,
        Guid? ownerId,
        bool skipDuplicates,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var existing = (await db.People.AsNoTracking()
            .Where(p => p.OwnerAccountId == ownerId)
            .Select(p => p.FullName)
            .ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var inserted = 0;
        var skipped = 0;
        foreach (var row in tables.Values.SelectMany(v => v))
        {
            var fullName = GetTrimmed(row, "FullName");
            if (skipDuplicates && existing.Contains(fullName))
            {
                skipped++;
                continue;
            }

            var (year, month, day) = ParseBirthday(GetTrimmed(row, "Birthday"));
            var person = new Person
            {
                OwnerAccountId = ownerId,
                FullName = fullName,
                Nickname = NullIfWhiteSpace(GetTrimmed(row, "Nickname")),
                BirthdayYear = year,
                BirthdayMonth = month,
                BirthdayDay = day,
                MuteBirthdays = ParseBool(GetTrimmed(row, "MuteBirthdays")),
                ExcludeFromGoogleSync = ParseBool(GetTrimmed(row, "ExcludeFromGoogleSync")),
                Notes = NullIfWhiteSpace(GetRaw(row, "Notes")),
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };

            foreach (var item in SplitItems(GetRaw(row, "Phones")))
            {
                var parts = item.Split(PartSeparator, StringSplitOptions.None);
                var label = parts.Length >= 2 ? parts[0].Trim() : MeridianDesk.Core.Resources.Strings.Core_DefaultPhoneMobile;
                var number = parts.Length >= 2 ? parts[1].Trim() : parts[0].Trim();
                var isWa = parts.Length >= 3 && ParseBool(parts[2]);
                if (string.IsNullOrWhiteSpace(number)) continue;
                person.Phones.Add(new PersonPhone
                {
                    Id = Guid.NewGuid(),
                    PersonId = person.Id,
                    Label = label,
                    RawNumber = number,
                    NormalizedE164 = number,
                    IsWhatsApp = isWa
                });
            }

            foreach (var item in SplitItems(GetRaw(row, "Emails")))
            {
                var parts = item.Split(PartSeparator, StringSplitOptions.None);
                var label = parts.Length >= 2 ? parts[0].Trim() : MeridianDesk.Core.Resources.Strings.Core_DefaultEmailPersonal;
                var email = parts.Length >= 2 ? parts[1].Trim() : parts[0].Trim();
                if (string.IsNullOrWhiteSpace(email)) continue;
                person.Emails.Add(new PersonEmail
                {
                    Id = Guid.NewGuid(),
                    PersonId = person.Id,
                    Label = label,
                    Email = email,
                    NormalizedEmail = email.ToLowerInvariant()
                });
            }

            foreach (var item in SplitItems(GetRaw(row, "Addresses")))
            {
                var parts = item.Split(PartSeparator, StringSplitOptions.None);
                var label = parts.Length >= 2 ? parts[0].Trim() : MeridianDesk.Core.Resources.Strings.Core_DefaultAddressHome;
                var addr = parts.Length >= 2 ? parts[1].Trim() : parts[0].Trim();
                if (string.IsNullOrWhiteSpace(addr)) continue;
                person.Addresses.Add(new PersonAddress
                {
                    Id = Guid.NewGuid(),
                    PersonId = person.Id,
                    Label = label,
                    AddressText = addr
                });
            }

            foreach (var item in SplitItems(GetRaw(row, "SocialProfiles")))
            {
                var parts = item.Split(PartSeparator, StringSplitOptions.None);
                var platform = parts.Length >= 2 ? parts[0].Trim() : "Web";
                var handle = parts.Length >= 2 ? parts[1].Trim() : parts[0].Trim();
                if (string.IsNullOrWhiteSpace(handle)) continue;
                person.SocialProfiles.Add(new PersonSocialProfile
                {
                    Id = Guid.NewGuid(),
                    PersonId = person.Id,
                    Platform = platform,
                    HandleOrUrl = handle
                });
            }

            db.People.Add(person);
            existing.Add(fullName);
            inserted++;
        }

        return (inserted, skipped);
    }

    private static async Task<(int Inserted, int Skipped)> ApplyCalendarAsync(
        MeridianDeskDbContext db,
        Dictionary<string, List<Dictionary<string, string>>> tables,
        Guid? ownerId,
        bool skipDuplicates,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var existing = (await db.ScheduleEvents.AsNoTracking()
            .Where(e => e.OwnerAccountId == ownerId)
            .Select(e => e.Title + "|" + e.StartAtUtc.ToString("O"))
            .ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var calendarsByName = (await db.CalendarSources
            .Where(c => c.ConnectedAccountId == ownerId)
            .ToListAsync(ct)).ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        var inserted = 0;
        var skipped = 0;
        foreach (var row in tables.Values.SelectMany(v => v))
        {
            var title = GetTrimmed(row, "Title");
            var start = DateTimeOffset.Parse(GetTrimmed(row, "StartAtUtc"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            var end = DateTimeOffset.Parse(GetTrimmed(row, "EndAtUtc"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            var key = title + "|" + start.ToString("O");
            if (skipDuplicates && existing.Contains(key))
            {
                skipped++;
                continue;
            }

            var calName = GetTrimmed(row, "CalendarName");
            Guid? calId = null;
            if (!string.IsNullOrWhiteSpace(calName))
            {
                if (!calendarsByName.TryGetValue(calName, out var cal))
                {
                    cal = new CalendarSource
                    {
                        ConnectedAccountId = ownerId,
                        ExternalCalendarId = $"imported-{Guid.NewGuid():N}",
                        Name = calName
                    };
                    db.CalendarSources.Add(cal);
                    calendarsByName[calName] = cal;
                }
                calId = cal.Id;
            }

            db.ScheduleEvents.Add(new ScheduleEvent
            {
                OwnerAccountId = ownerId,
                CalendarSourceId = calId,
                Title = title,
                Description = NullIfWhiteSpace(GetRaw(row, "Description")),
                Location = NullIfWhiteSpace(GetTrimmed(row, "Location")),
                StartAtUtc = start,
                EndAtUtc = end,
                TimeZoneId = string.IsNullOrWhiteSpace(GetTrimmed(row, "TimeZoneId")) ? TimeZoneInfo.Utc.Id : GetTrimmed(row, "TimeZoneId"),
                IsAllDay = ParseBool(GetTrimmed(row, "IsAllDay")),
                AllDayStartDate = ParseDateOnlyNullable(GetTrimmed(row, "AllDayStartDate")),
                AllDayEndDate = ParseDateOnlyNullable(GetTrimmed(row, "AllDayEndDate")),
                IsCancelled = ParseBool(GetTrimmed(row, "IsCancelled")),
                SyncState = ownerId.HasValue ? SyncState.Pending : SyncState.Synced,
                UpdatedAtUtc = now
            });
            existing.Add(key);
            inserted++;
        }

        return (inserted, skipped);
    }

    private static async Task<(int Inserted, int Skipped)> ApplyTasksAsync(
        MeridianDeskDbContext db,
        Dictionary<string, List<Dictionary<string, string>>> tables,
        Guid? ownerId,
        bool skipDuplicates,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var existing = (await db.TodoTasks.AsNoTracking()
            .Where(t => t.OwnerAccountId == ownerId)
            .Select(t => t.ListName + "|" + t.Title)
            .ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var inserted = 0;
        var skipped = 0;
        foreach (var row in tables.Values.SelectMany(v => v))
        {
            var listName = string.IsNullOrWhiteSpace(GetTrimmed(row, "ListName"))
                ? MeridianDesk.Core.Resources.Strings.Core_MyTasks
                : GetTrimmed(row, "ListName");
            var title = GetTrimmed(row, "Title");
            var key = listName + "|" + title;
            if (skipDuplicates && existing.Contains(key))
            {
                skipped++;
                continue;
            }

            var subtasks = SplitItems(GetRaw(row, "Subtasks")).Select(item =>
            {
                var parts = item.Split(PartSeparator, StringSplitOptions.None);
                return new TodoTaskSubtask(parts[0].Trim(), parts.Length >= 2 && ParseBool(parts[1]));
            }).ToList();

            var recurrence = Enum.TryParse<TaskRecurrenceKind>(GetTrimmed(row, "Recurrence"), true, out var rec)
                ? rec
                : TaskRecurrenceKind.None;

            db.TodoTasks.Add(new TodoTask
            {
                OwnerAccountId = ownerId,
                ListName = listName,
                Title = title,
                Notes = NullIfWhiteSpace(GetRaw(row, "Notes")),
                DueDate = ParseDateOnlyNullable(GetTrimmed(row, "DueDate")),
                LocalReminderTime = TimeOnly.TryParse(GetTrimmed(row, "LocalReminderTime"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var rem) ? rem : null,
                IsStarred = ParseBool(GetTrimmed(row, "IsStarred")),
                Recurrence = recurrence,
                SubtasksJson = TodoTaskHelper.SerializeSubtasks(subtasks),
                IsCompleted = ParseBool(GetTrimmed(row, "IsCompleted")),
                CompletedAtUtc = DateTimeOffset.TryParse(GetTrimmed(row, "CompletedAtUtc"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var comp) ? comp : null,
                SyncState = ownerId.HasValue ? SyncState.Pending : SyncState.Synced,
                UpdatedAtUtc = now
            });
            existing.Add(key);
            inserted++;
        }

        return (inserted, skipped);
    }

    private static async Task<(int Inserted, int Skipped)> ApplyNotesAsync(
        MeridianDeskDbContext db,
        Dictionary<string, List<Dictionary<string, string>>> tables,
        Guid? ownerId,
        bool skipDuplicates,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var existing = (await db.Notes.AsNoTracking()
            .Where(n => n.OwnerAccountId == ownerId)
            .Select(n => n.Title + "|" + n.Body)
            .ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);

        var groups = (await db.NoteGroups
            .Where(g => g.OwnerAccountId == ownerId)
            .ToListAsync(ct)).ToDictionary(g => g.Name, StringComparer.OrdinalIgnoreCase);

        var inserted = 0;
        var skipped = 0;
        foreach (var row in tables.Values.SelectMany(v => v))
        {
            var title = GetTrimmed(row, "Title");
            var body = GetRaw(row, "Body");
            var key = title + "|" + body;
            if (skipDuplicates && existing.Contains(key))
            {
                skipped++;
                continue;
            }

            Guid? groupId = null;
            var groupName = GetTrimmed(row, "GroupName");
            if (!string.IsNullOrWhiteSpace(groupName))
            {
                if (!groups.TryGetValue(groupName, out var grp))
                {
                    grp = new NoteGroup
                    {
                        OwnerAccountId = ownerId,
                        Name = groupName,
                        SortOrder = groups.Count
                    };
                    db.NoteGroups.Add(grp);
                    groups[groupName] = grp;
                }
                groupId = grp.Id;
            }

            db.Notes.Add(new NoteItem
            {
                OwnerAccountId = ownerId,
                GroupId = groupId,
                Title = title,
                Body = body,
                SortOrder = int.TryParse(GetTrimmed(row, "SortOrder"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sort) ? sort : 0,
                ExcludeFromGoogleSync = ParseBool(GetTrimmed(row, "ExcludeFromGoogleSync")),
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            existing.Add(key);
            inserted++;
        }

        return (inserted, skipped);
    }

    private static async Task<(int Inserted, int Skipped)> ApplyFinanceAsync(
        MeridianDeskDbContext db,
        Dictionary<string, List<Dictionary<string, string>>> tables,
        Guid? ownerId,
        bool skipDuplicates,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var accountsByName = (await db.PaymentAccounts
            .Where(a => a.OwnerAccountId == ownerId)
            .ToListAsync(ct)).ToDictionary(a => a.Name, StringComparer.OrdinalIgnoreCase);

        var existingPurchases = (await db.Purchases.AsNoTracking()
            .Where(p => p.OwnerAccountId == ownerId)
            .Select(p => p.Description + "|" + p.PurchaseDate.ToString("yyyy-MM-dd") + "|" + p.TotalAmountCents)
            .ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var inserted = 0;
        var skipped = 0;

        PaymentAccount EnsureAccount(string name)
        {
            var effective = string.IsNullOrWhiteSpace(name) ? "Imported Account" : name.Trim();
            if (!accountsByName.TryGetValue(effective, out var acc))
            {
                acc = new PaymentAccount
                {
                    OwnerAccountId = ownerId,
                    Name = effective,
                    Kind = PaymentAccountKind.StandaloneAccount
                };
                db.PaymentAccounts.Add(acc);
                accountsByName[effective] = acc;
            }
            return acc;
        }

        if (tables.TryGetValue("Accounts", out var accountRows))
        {
            foreach (var row in accountRows)
            {
                var name = GetTrimmed(row, "Name");
                if (accountsByName.ContainsKey(name))
                {
                    skipped++;
                    continue;
                }

                var acc = new PaymentAccount
                {
                    OwnerAccountId = ownerId,
                    Name = name,
                    Kind = Enum.TryParse<PaymentAccountKind>(GetTrimmed(row, "Kind"), true, out var k) ? k : PaymentAccountKind.StandaloneAccount,
                    DueDayOfMonth = int.TryParse(GetTrimmed(row, "DueDayOfMonth"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var due) ? Math.Clamp(due, 1, 31) : 10,
                    ClosingRuleKind = Enum.TryParse<ClosingRuleKind>(GetTrimmed(row, "ClosingRuleKind"), true, out var cr) ? cr : ClosingRuleKind.DaysBeforeDueDate,
                    ClosingDayOrOffset = int.TryParse(GetTrimmed(row, "ClosingDayOrOffset"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var co) ? Math.Clamp(co, 1, 31) : 7,
                    ClosingDayBehavior = Enum.TryParse<ClosingDayPurchaseRule>(GetTrimmed(row, "ClosingDayBehavior"), true, out var cb) ? cb : ClosingDayPurchaseRule.NextCycle
                };
                db.PaymentAccounts.Add(acc);
                accountsByName[name] = acc;
                inserted++;
            }
        }

        var purchaseByDesc = new Dictionary<string, Purchase>(StringComparer.OrdinalIgnoreCase);
        if (tables.TryGetValue("Purchases", out var purchaseRows))
        {
            foreach (var row in purchaseRows)
            {
                var desc = GetTrimmed(row, "Description");
                var date = DateOnly.Parse(GetTrimmed(row, "PurchaseDate"), CultureInfo.InvariantCulture);
                var amount = long.Parse(GetTrimmed(row, "TotalAmountCents"), NumberStyles.Integer, CultureInfo.InvariantCulture);
                var key = $"{desc}|{date:yyyy-MM-dd}|{amount}";
                if (skipDuplicates && existingPurchases.Contains(key))
                {
                    skipped++;
                    continue;
                }

                var account = EnsureAccount(GetTrimmed(row, "AccountName"));
                var purchase = new Purchase
                {
                    OwnerAccountId = ownerId,
                    PaymentAccountId = account.Id,
                    Description = desc,
                    VendorName = NullIfWhiteSpace(GetTrimmed(row, "VendorName")),
                    TotalAmountCents = amount,
                    PurchaseDate = date,
                    Modality = Enum.TryParse<PurchaseModality>(GetTrimmed(row, "Modality"), true, out var mod) ? mod : PurchaseModality.CashOrSingle,
                    InstallmentCount = int.TryParse(GetTrimmed(row, "InstallmentCount"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var inst) ? Math.Max(1, inst) : 1,
                    ExcludeFromGoogleSync = ParseBool(GetTrimmed(row, "ExcludeFromGoogleSync")),
                    CreatedAtUtc = now
                };
                db.Purchases.Add(purchase);
                purchaseByDesc[desc] = purchase;
                existingPurchases.Add(key);
                inserted++;
            }
        }

        var obligationByDesc = new Dictionary<string, FinancialObligation>(StringComparer.OrdinalIgnoreCase);
        if (tables.TryGetValue("Obligations", out var obligationRows))
        {
            foreach (var row in obligationRows)
            {
                var desc = GetTrimmed(row, "Description");
                var account = EnsureAccount(GetTrimmed(row, "AccountName"));
                var purDesc = GetTrimmed(row, "PurchaseDescription");
                if (!purchaseByDesc.TryGetValue(purDesc, out var pur))
                {
                    pur = new Purchase
                    {
                        OwnerAccountId = ownerId,
                        PaymentAccountId = account.Id,
                        Description = string.IsNullOrWhiteSpace(purDesc) ? desc : purDesc,
                        TotalAmountCents = long.TryParse(GetTrimmed(row, "AmountCents"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var a) ? a : 0,
                        PurchaseDate = DateOnly.Parse(GetTrimmed(row, "DueDate"), CultureInfo.InvariantCulture),
                        CreatedAtUtc = now
                    };
                    db.Purchases.Add(pur);
                    purchaseByDesc[pur.Description] = pur;
                }

                var dueDate = DateOnly.Parse(GetTrimmed(row, "DueDate"), CultureInfo.InvariantCulture);
                var ob = new FinancialObligation
                {
                    OwnerAccountId = ownerId,
                    PurchaseId = pur.Id,
                    PaymentAccountId = account.Id,
                    StableKey = $"{pur.Id:N}-{Guid.NewGuid():N}",
                    Description = desc,
                    VendorName = NullIfWhiteSpace(GetTrimmed(row, "VendorName")),
                    InstallmentNumber = int.TryParse(GetTrimmed(row, "InstallmentNumber"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var instNo) ? instNo : 1,
                    TotalInstallments = int.TryParse(GetTrimmed(row, "TotalInstallments"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var totInst) ? totInst : 1,
                    DueDate = dueDate,
                    InvoiceReferenceMonth = ParseDateOnlyNullable(GetTrimmed(row, "InvoiceReferenceMonth")) ?? new DateOnly(dueDate.Year, dueDate.Month, 1),
                    AmountCents = long.TryParse(GetTrimmed(row, "AmountCents"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var amt) ? amt : 0,
                    PaidAmountCents = long.TryParse(GetTrimmed(row, "PaidAmountCents"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var paid) ? paid : 0,
                    IsCancelled = ParseBool(GetTrimmed(row, "IsCancelled")),
                    UpdatedAtUtc = now
                };
                db.FinancialObligations.Add(ob);
                obligationByDesc[desc] = ob;
                inserted++;
            }
        }

        if (tables.TryGetValue("Balances", out var balanceRows))
        {
            foreach (var row in balanceRows)
            {
                db.BalanceSnapshots.Add(new BalanceSnapshot
                {
                    OwnerAccountId = ownerId,
                    AsOfDate = DateOnly.Parse(GetTrimmed(row, "AsOfDate"), CultureInfo.InvariantCulture),
                    AmountCents = long.Parse(GetTrimmed(row, "AmountCents"), NumberStyles.Integer, CultureInfo.InvariantCulture),
                    Note = GetRaw(row, "Note"),
                    CreatedAtUtc = now
                });
                inserted++;
            }
        }

        var incomeByDesc = new Dictionary<string, ExpectedIncome>(StringComparer.OrdinalIgnoreCase);
        if (tables.TryGetValue("Incomes", out var incomeRows))
        {
            foreach (var row in incomeRows)
            {
                var inc = new ExpectedIncome
                {
                    OwnerAccountId = ownerId,
                    Description = GetTrimmed(row, "Description"),
                    ExpectedDate = DateOnly.Parse(GetTrimmed(row, "ExpectedDate"), CultureInfo.InvariantCulture),
                    AmountCents = long.Parse(GetTrimmed(row, "AmountCents"), NumberStyles.Integer, CultureInfo.InvariantCulture),
                    ReceivedAmountCents = long.TryParse(GetTrimmed(row, "ReceivedAmountCents"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rec) ? rec : 0,
                    IsCancelled = ParseBool(GetTrimmed(row, "IsCancelled"))
                };
                db.ExpectedIncomes.Add(inc);
                incomeByDesc[inc.Description] = inc;
                inserted++;
            }
        }

        if (tables.TryGetValue("Settlements", out var settlementRows))
        {
            foreach (var row in settlementRows)
            {
                var kind = Enum.TryParse<SettlementKind>(GetTrimmed(row, "Kind"), true, out var sk) ? sk : SettlementKind.ObligationPayment;
                var targetDesc = GetTrimmed(row, "TargetDescription");
                db.SettlementEntries.Add(new SettlementEntry
                {
                    OwnerAccountId = ownerId,
                    Kind = kind,
                    FinancialObligationId = kind == SettlementKind.ObligationPayment && obligationByDesc.TryGetValue(targetDesc, out var ob) ? ob.Id : null,
                    ExpectedIncomeId = kind == SettlementKind.IncomeReceipt && incomeByDesc.TryGetValue(targetDesc, out var inc) ? inc.Id : null,
                    SettledDate = DateOnly.Parse(GetTrimmed(row, "SettledDate"), CultureInfo.InvariantCulture),
                    AmountCents = long.Parse(GetTrimmed(row, "AmountCents"), NumberStyles.Integer, CultureInfo.InvariantCulture),
                    Note = NullIfWhiteSpace(GetRaw(row, "Note")),
                    CreatedAtUtc = now
                });
                inserted++;
            }
        }

        return (inserted, skipped);
    }

    private static async Task<(int Inserted, int Skipped)> ApplySubscriptionsAsync(
        MeridianDeskDbContext db,
        Dictionary<string, List<Dictionary<string, string>>> tables,
        Guid? ownerId,
        bool skipDuplicates,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var existing = (await db.Subscriptions.AsNoTracking()
            .Where(s => s.OwnerAccountId == ownerId)
            .Select(s => s.ServiceName)
            .ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var inserted = 0;
        var skipped = 0;
        foreach (var row in tables.Values.SelectMany(v => v))
        {
            var serviceName = GetTrimmed(row, "ServiceName");
            if (skipDuplicates && existing.Contains(serviceName))
            {
                skipped++;
                continue;
            }

            var sub = new SubscriptionItem
            {
                OwnerAccountId = ownerId,
                ServiceName = serviceName,
                PaidBy = string.IsNullOrWhiteSpace(GetTrimmed(row, "PaidBy")) ? "Eu" : GetTrimmed(row, "PaidBy"),
                IsPaidBySelf = !row.ContainsKey("IsPaidBySelf") || ParseBool(GetTrimmed(row, "IsPaidBySelf")),
                InformativeAmountCents = long.TryParse(GetTrimmed(row, "InformativeAmountCents"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var amt) ? amt : 0,
                NextRenewalDate = DateOnly.Parse(GetTrimmed(row, "NextRenewalDate"), CultureInfo.InvariantCulture),
                PeriodUnit = Enum.TryParse<RecurrenceUnit>(GetTrimmed(row, "PeriodUnit"), true, out var unit) ? unit : RecurrenceUnit.Months,
                PeriodInterval = int.TryParse(GetTrimmed(row, "PeriodInterval"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var iv) ? Math.Max(1, iv) : 1,
                LeadDays = int.TryParse(GetTrimmed(row, "LeadDays"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ld) ? Math.Max(0, ld) : 7,
                ReminderOffsetsDaysJson = string.IsNullOrWhiteSpace(GetTrimmed(row, "ReminderOffsetsDaysJson")) ? "[30,7,0]" : GetTrimmed(row, "ReminderOffsetsDaysJson"),
                IsActive = !row.ContainsKey("IsActive") || ParseBool(GetTrimmed(row, "IsActive")),
                ExcludeFromGoogleSync = ParseBool(GetTrimmed(row, "ExcludeFromGoogleSync")),
                UpdatedAtUtc = now
            };

            foreach (var item in SplitItems(GetRaw(row, "History")))
            {
                var parts = item.Split(PartSeparator, StringSplitOptions.None);
                var entryDate = parts.Length >= 2 && DateOnly.TryParse(parts[0].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                    ? d
                    : DateOnly.FromDateTime(now.UtcDateTime);
                var content = parts.Length >= 2 ? parts[1].Trim() : parts[0].Trim();
                if (string.IsNullOrWhiteSpace(content)) continue;
                sub.History.Add(new SubscriptionNote
                {
                    Id = Guid.NewGuid(),
                    OwnerAccountId = ownerId,
                    SubscriptionItemId = sub.Id,
                    EntryDate = entryDate,
                    Content = content,
                    CreatedAtUtc = now
                });
            }

            db.Subscriptions.Add(sub);
            existing.Add(serviceName);
            inserted++;
        }

        return (inserted, skipped);
    }

    private static async Task<(int Inserted, int Skipped)> ApplyFocusAsync(
        MeridianDeskDbContext db,
        Dictionary<string, List<Dictionary<string, string>>> tables,
        Guid? ownerId,
        bool skipDuplicates,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var existing = (await db.FocusTimeSegments.AsNoTracking()
            .Where(f => f.OwnerAccountId == ownerId)
            .Select(f => f.TaskTitle + "|" + f.StartedAtUtc.ToString("O") + "|" + f.ElapsedTicks)
            .ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);

        var inserted = 0;
        var skipped = 0;
        foreach (var row in tables.Values.SelectMany(v => v))
        {
            var title = GetTrimmed(row, "TaskTitle");
            var started = DateTimeOffset.Parse(GetTrimmed(row, "StartedAtUtc"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            var ticks = long.Parse(GetTrimmed(row, "ElapsedTicks"), NumberStyles.Integer, CultureInfo.InvariantCulture);
            var key = $"{title}|{started:O}|{ticks}";
            if (skipDuplicates && existing.Contains(key))
            {
                skipped++;
                continue;
            }

            db.FocusTimeSegments.Add(new FocusTimeSegment
            {
                OwnerAccountId = ownerId,
                TaskTitle = title,
                StartedAtUtc = started,
                EndedAtUtc = DateTimeOffset.TryParse(GetTrimmed(row, "EndedAtUtc"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var ended) ? ended : null,
                ElapsedTicks = ticks,
                IsAdjustment = ParseBool(GetTrimmed(row, "IsAdjustment")),
                ExcludeFromGoogleSync = ParseBool(GetTrimmed(row, "ExcludeFromGoogleSync")),
                UpdatedAtUtc = now,
                SyncState = ownerId.HasValue ? SyncState.Pending : SyncState.Synced
            });
            existing.Add(key);
            inserted++;
        }

        return (inserted, skipped);
    }

    private static IReadOnlyList<string?> BuildSampleRow(AppDomainCategory domain) => domain switch
    {
        AppDomainCategory.Contacts =>
            ["Jane Doe", "Jane", "1990-05-15", "false", "false", "Sample contact", "Mobile | +5511999999999 | true", "Personal | jane@example.com", "Home | 123 Main St", "GitHub | @janedoe"],
        AppDomainCategory.Calendar =>
            ["Personal", "Weekly Planning", "Review goals", "Home Office", "2026-06-01T12:00:00+00:00", "2026-06-01T13:00:00+00:00", "UTC", "false", "", "", "false"],
        AppDomainCategory.Tasks =>
            ["My Tasks", "Prepare quarterly summary", "Check figures", "2026-06-10", "09:00", "true", "Monthly", "Draft | false || Review | false", "false", ""],
        AppDomainCategory.Notes =>
            ["Projects", "Release Checklist", "Verify backups and tests", "1", "false"],
        AppDomainCategory.Finance =>
            ["Main Card", "Office Monitor", "TechStore", "129900", "2026-06-01", "Installments", "3", "false"],
        AppDomainCategory.Subscriptions =>
            ["Cloud Storage", "Eu", "true", "2990", "2026-07-01", "Months", "1", "7", "[30,7,0]", "true", "false", "2026-06-01 | Renewed annually"],
        AppDomainCategory.Focus =>
            ["Deep Work Session", "2026-06-01T14:00:00+00:00", "2026-06-01T14:45:00+00:00", TimeSpan.FromMinutes(45).Ticks.ToString(CultureInfo.InvariantCulture), "false", "false"],
        _ => []
    };

    private static string FormatBirthday(int? year, int? month, int? day)
    {
        if (!month.HasValue || !day.HasValue)
            return string.Empty;
        return year.HasValue
            ? $"{year.Value:D4}-{month.Value:D2}-{day.Value:D2}"
            : $"{month.Value:D2}-{day.Value:D2}";
    }

    private static (int? Year, int? Month, int? Day) ParseBirthday(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return (null, null, null);
        var parts = raw.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 3 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) &&
            int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var d))
            return (y, m, d);
        if (parts.Length == 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m2) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var d2))
            return (null, m2, d2);
        return (null, null, null);
    }

    private static string FormatBool(bool value) => value ? "true" : "false";

    private static bool ParseBool(string raw) =>
        raw.Equals("true", StringComparison.OrdinalIgnoreCase) ||
        raw.Equals("1", StringComparison.Ordinal) ||
        raw.Equals("sim", StringComparison.OrdinalIgnoreCase) ||
        raw.Equals("yes", StringComparison.OrdinalIgnoreCase);

    private static DateOnly? ParseDateOnlyNullable(string raw) =>
        DateOnly.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    private static string GetTrimmed(Dictionary<string, string> row, string key) =>
        row.TryGetValue(key, out var val) ? val.Trim() : string.Empty;

    private static string GetRaw(Dictionary<string, string> row, string key) =>
        row.TryGetValue(key, out var val) ? val : string.Empty;

    private static string? NullIfWhiteSpace(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    private static IEnumerable<string> SplitItems(string raw) =>
        string.IsNullOrWhiteSpace(raw)
            ? []
            : raw.Split(ItemSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string SanitizeFileNameSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Trim().ToLowerInvariant()
            .Select(c => Array.IndexOf(invalid, c) >= 0 || c == ' ' ? '_' : c)
            .ToArray();
        return chars.Length == 0 ? "local" : new string(chars);
    }
}
