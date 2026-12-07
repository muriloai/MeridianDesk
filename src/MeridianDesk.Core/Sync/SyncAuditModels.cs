using System.Globalization;
using System.Text.Json;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Schedule;

namespace MeridianDesk.Core.Sync;

public enum SyncAuditDomainKind
{
    Contact = 0,
    Event = 1,
    Task = 2
}

public enum SyncAuditItemState
{
    PendingCreate = 0,
    PendingUpdate = 1,
    PendingDelete = 2,
    Conflict = 3,
    Synced = 4
}

public enum ContactSearchMatchMode
{
    Contains = 0,
    StartsWith = 1,
    EndsWith = 2
}

public sealed record AuditLabeledValue(string Value, string Label);

public sealed record ContactAuditSnapshot(
    string FullName,
    string? Nickname,
    int? BirthdayMonth,
    int? BirthdayDay,
    int? BirthdayYear,
    IReadOnlyList<AuditLabeledValue> Phones,
    IReadOnlyList<AuditLabeledValue> Emails,
    IReadOnlyList<AuditLabeledValue> Addresses,
    string? Notes)
{
    public static ContactAuditSnapshot FromPerson(Person person) =>
        new(
            (person.FullName ?? string.Empty).Trim(),
            string.IsNullOrWhiteSpace(person.Nickname) ? null : person.Nickname.Trim(),
            person.BirthdayMonth,
            person.BirthdayDay,
            person.BirthdayYear,
            person.Phones
                .Where(p => !string.IsNullOrWhiteSpace(p.NormalizedE164 ?? p.RawNumber))
                .Select(p => new AuditLabeledValue(
                    PhoneNormalizer.FormatBrDisplay(p.NormalizedE164 ?? p.RawNumber, p.Label),
                    string.IsNullOrWhiteSpace(p.Label) ? Strings.Core_DefaultPhoneMobile : p.Label.Trim()))
                .ToList(),
            person.Emails
                .Where(e => !string.IsNullOrWhiteSpace(e.Email))
                .Select(e => new AuditLabeledValue(
                    e.Email.Trim(),
                    string.IsNullOrWhiteSpace(e.Label) ? Strings.Core_DefaultEmailPersonal : e.Label.Trim()))
                .ToList(),
            person.Addresses
                .Where(a => !string.IsNullOrWhiteSpace(a.AddressText))
                .Select(a => new AuditLabeledValue(
                    a.AddressText.Trim(),
                    string.IsNullOrWhiteSpace(a.Label) ? Strings.Core_DefaultAddressHome : a.Label.Trim()))
                .ToList(),
            string.IsNullOrWhiteSpace(person.Notes) ? null : person.Notes.Trim());

    public static ContactAuditSnapshot FromRemote(RemoteContactPayload remote) =>
        new(
            (remote.FullName ?? string.Empty).Trim(),
            string.IsNullOrWhiteSpace(remote.Nickname) ? null : remote.Nickname.Trim(),
            remote.BirthdayMonth,
            remote.BirthdayDay,
            remote.BirthdayYear,
            remote.Phones
                .Where(p => !string.IsNullOrWhiteSpace(p.Number))
                .Select(p =>
                {
                    var (norm, _) = PhoneNormalizer.Normalize(p.Number);
                    var lbl = string.IsNullOrWhiteSpace(p.Label) ? Strings.Core_DefaultPhoneMobile : p.Label.Trim();
                    return new AuditLabeledValue(PhoneNormalizer.FormatBrDisplay(norm ?? p.Number, lbl), lbl);
                })
                .ToList(),
            remote.Emails
                .Where(e => !string.IsNullOrWhiteSpace(e.Email))
                .Select(e => new AuditLabeledValue(
                    e.Email.Trim(),
                    string.IsNullOrWhiteSpace(e.Label) ? Strings.Core_DefaultEmailPersonal : e.Label.Trim()))
                .ToList(),
            remote.Addresses
                .Where(a => !string.IsNullOrWhiteSpace(a.Address))
                .Select(a => new AuditLabeledValue(
                    a.Address.Trim(),
                    string.IsNullOrWhiteSpace(a.Label) ? Strings.Core_DefaultAddressHome : a.Label.Trim()))
                .ToList(),
            string.IsNullOrWhiteSpace(remote.Notes) ? null : remote.Notes.Trim());

    public string Serialize() => JsonSerializer.Serialize(this);

    public static ContactAuditSnapshot? TryDeserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<ContactAuditSnapshot>(json);
        }
        catch
        {
            return null;
        }
    }

    public static string FormatBirthday(int? day, int? month, int? year)
    {
        if (!day.HasValue || !month.HasValue)
            return Strings.Common_EmptyParen;
        return year.HasValue
            ? $"{day.Value:D2}/{month.Value:D2}/{year.Value:D4}"
            : $"{day.Value:D2}/{month.Value:D2}";
    }

    public static string FormatList(IReadOnlyList<AuditLabeledValue>? items)
    {
        if (items is null || items.Count == 0)
            return Strings.Common_EmptyParen;
        return string.Join("; ", items.Select(i => $"{i.Value} ({i.Label})"));
    }

    public static IReadOnlyList<SyncFieldDiff> ComputeDiffs(
        ContactAuditSnapshot? baseSnap,
        ContactAuditSnapshot localSnap,
        ContactAuditSnapshot? remoteSnap)
    {
        var list = new List<SyncFieldDiff>(7);
        AddDiff(list, Strings.Core_FieldName,
            baseSnap is null ? Strings.Common_NewRecordParen : DisplayText(baseSnap.FullName),
            DisplayText(localSnap.FullName),
            remoteSnap is null ? null : DisplayText(remoteSnap.FullName));

        AddDiff(list, Strings.Core_FieldNickname,
            baseSnap is null ? Strings.Common_EmptyParen : DisplayText(baseSnap.Nickname),
            DisplayText(localSnap.Nickname),
            remoteSnap is null ? null : DisplayText(remoteSnap.Nickname));

        AddDiff(list, Strings.Core_FieldBirthday,
            baseSnap is null ? Strings.Common_EmptyParen : FormatBirthday(baseSnap.BirthdayDay, baseSnap.BirthdayMonth, baseSnap.BirthdayYear),
            FormatBirthday(localSnap.BirthdayDay, localSnap.BirthdayMonth, localSnap.BirthdayYear),
            remoteSnap is null ? null : FormatBirthday(remoteSnap.BirthdayDay, remoteSnap.BirthdayMonth, remoteSnap.BirthdayYear));

        AddDiff(list, Strings.Core_FieldPhones,
            baseSnap is null ? Strings.Common_EmptyParen : FormatList(baseSnap.Phones),
            FormatList(localSnap.Phones),
            remoteSnap is null ? null : FormatList(remoteSnap.Phones));

        AddDiff(list, Strings.Core_FieldEmails,
            baseSnap is null ? Strings.Common_EmptyParen : FormatList(baseSnap.Emails),
            FormatList(localSnap.Emails),
            remoteSnap is null ? null : FormatList(remoteSnap.Emails));

        AddDiff(list, Strings.Core_FieldAddresses,
            baseSnap is null ? Strings.Common_EmptyParen : FormatList(baseSnap.Addresses),
            FormatList(localSnap.Addresses),
            remoteSnap is null ? null : FormatList(remoteSnap.Addresses));

        AddDiff(list, Strings.Core_FieldNotes,
            baseSnap is null ? Strings.Common_EmptyParen : DisplayText(baseSnap.Notes),
            DisplayText(localSnap.Notes),
            remoteSnap is null ? null : DisplayText(remoteSnap.Notes));

        return list;
    }

    private static string DisplayText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? Strings.Common_EmptyParen : value.Trim();

    internal static void AddDiff(
        List<SyncFieldDiff> target,
        string fieldName,
        string baseVal,
        string localVal,
        string? remoteVal)
    {
        var changedLocal = !string.Equals(baseVal, localVal, StringComparison.Ordinal);
        var changedRemote = remoteVal is not null && !string.Equals(baseVal, remoteVal, StringComparison.Ordinal);
        var isConflictPoint = remoteVal is not null
            && !string.Equals(localVal, remoteVal, StringComparison.Ordinal)
            && (changedLocal || changedRemote);

        if (changedLocal || changedRemote || isConflictPoint)
        {
            target.Add(new SyncFieldDiff(
                fieldName,
                baseVal,
                localVal,
                remoteVal,
                changedLocal,
                changedRemote,
                isConflictPoint));
        }
    }
}

public sealed record EventAuditSnapshot(
    string Title,
    string? Description,
    string? Location,
    DateTimeOffset StartAtUtc,
    DateTimeOffset EndAtUtc,
    string TimeZoneId,
    bool IsAllDay,
    DateOnly? AllDayStartDate,
    DateOnly? AllDayEndDate,
    bool IsCancelled)
{
    public static EventAuditSnapshot FromEntity(ScheduleEvent ev) =>
        new(
            (ev.Title ?? string.Empty).Trim(),
            string.IsNullOrWhiteSpace(ev.Description) ? null : ev.Description.Trim(),
            string.IsNullOrWhiteSpace(ev.Location) ? null : ev.Location.Trim(),
            ev.StartAtUtc,
            ev.EndAtUtc,
            ev.TimeZoneId,
            ev.IsAllDay,
            ev.AllDayStartDate,
            ev.AllDayEndDate,
            ev.IsCancelled);

    public static EventAuditSnapshot FromRemote(RemoteEventPayload remote) =>
        new(
            (remote.Title ?? string.Empty).Trim(),
            string.IsNullOrWhiteSpace(remote.Description) ? null : remote.Description.Trim(),
            string.IsNullOrWhiteSpace(remote.Location) ? null : remote.Location.Trim(),
            remote.StartAtUtc,
            remote.EndAtUtc,
            remote.TimeZoneId,
            remote.IsAllDay,
            remote.AllDayStartDate,
            remote.AllDayEndDate,
            remote.IsCancelled);

    public string Serialize() => JsonSerializer.Serialize(this);

    public static EventAuditSnapshot? TryDeserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        { return JsonSerializer.Deserialize<EventAuditSnapshot>(json); }
        catch { return null; }
    }

    public string FormatScheduleWindow()
    {
        if (IsAllDay && AllDayStartDate.HasValue)
        {
            return Strings.Format(Strings.Core_AllDayParen, AllDayStartDate.Value);
        }
        var s = StartAtUtc.ToLocalTime();
        var e = EndAtUtc.ToLocalTime();
        return Strings.Format(Strings.Core_EventWindowFormat, s, e);
    }

    public static IReadOnlyList<SyncFieldDiff> ComputeDiffs(
        EventAuditSnapshot? baseSnap,
        EventAuditSnapshot localSnap,
        EventAuditSnapshot? remoteSnap)
    {
        var list = new List<SyncFieldDiff>(4);
        ContactAuditSnapshot.AddDiff(list, Strings.Core_FieldTitle,
            baseSnap is null ? Strings.Common_NewRecordParen : Txt(baseSnap.Title),
            Txt(localSnap.Title),
            remoteSnap is null ? null : Txt(remoteSnap.Title));

        ContactAuditSnapshot.AddDiff(list, Strings.Core_FieldDateTime,
            baseSnap is null ? Strings.Common_EmptyParen : baseSnap.FormatScheduleWindow(),
            localSnap.FormatScheduleWindow(),
            remoteSnap?.FormatScheduleWindow());

        ContactAuditSnapshot.AddDiff(list, Strings.Core_FieldLocation,
            baseSnap is null ? Strings.Common_EmptyParen : Txt(baseSnap.Location),
            Txt(localSnap.Location),
            remoteSnap is null ? null : Txt(remoteSnap.Location));

        ContactAuditSnapshot.AddDiff(list, Strings.Core_FieldDescription,
            baseSnap is null ? Strings.Common_EmptyParen : Txt(baseSnap.Description),
            Txt(localSnap.Description),
            remoteSnap is null ? null : Txt(remoteSnap.Description));

        if (remoteSnap is not null && remoteSnap.IsCancelled != localSnap.IsCancelled)
        {
            ContactAuditSnapshot.AddDiff(list, Strings.Core_FieldStatus,
                baseSnap?.IsCancelled == true ? Strings.Common_Cancelled : Strings.Common_Active,
                localSnap.IsCancelled ? Strings.Common_Cancelled : Strings.Common_Active,
                remoteSnap.IsCancelled ? Strings.Core_CancelledInCloud : Strings.Core_ActiveInCloud);
        }

        return list;
    }

    private static string Txt(string? v) => string.IsNullOrWhiteSpace(v) ? Strings.Common_EmptyParen : v.Trim();
}

public sealed record TaskAuditSnapshot(
    string Title,
    string? Notes,
    DateOnly? DueDate,
    bool IsCompleted)
{
    public static TaskAuditSnapshot FromEntity(TodoTask task) =>
        new(
            (task.Title ?? string.Empty).Trim(),
            string.IsNullOrWhiteSpace(task.Notes) ? null : task.Notes.Trim(),
            task.DueDate,
            task.IsCompleted);

    public static TaskAuditSnapshot FromRemote(RemoteTaskPayload remote) =>
        new(
            (remote.Title ?? string.Empty).Trim(),
            string.IsNullOrWhiteSpace(remote.Notes) ? null : remote.Notes.Trim(),
            remote.DueDate,
            remote.IsCompleted);

    public string Serialize() => JsonSerializer.Serialize(this);

    public static TaskAuditSnapshot? TryDeserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        { return JsonSerializer.Deserialize<TaskAuditSnapshot>(json); }
        catch { return null; }
    }

    public static IReadOnlyList<SyncFieldDiff> ComputeDiffs(
        TaskAuditSnapshot? baseSnap,
        TaskAuditSnapshot localSnap,
        TaskAuditSnapshot? remoteSnap)
    {
        var list = new List<SyncFieldDiff>(4);
        ContactAuditSnapshot.AddDiff(list, Strings.Core_FieldTitle,
            baseSnap is null ? Strings.Common_NewRecordParen : Txt(baseSnap.Title),
            Txt(localSnap.Title),
            remoteSnap is null ? null : Txt(remoteSnap.Title));

        ContactAuditSnapshot.AddDiff(list, Strings.Core_FieldDueDate,
            baseSnap is null ? Strings.Common_EmptyParen : FormatDue(baseSnap.DueDate),
            FormatDue(localSnap.DueDate),
            remoteSnap is null ? null : FormatDue(remoteSnap.DueDate));

        ContactAuditSnapshot.AddDiff(list, Strings.Core_FieldTaskStatus,
            baseSnap is null ? Strings.Common_NewParen : (baseSnap.IsCompleted ? Strings.Core_Completed : Strings.Core_Pending),
            localSnap.IsCompleted ? Strings.Core_Completed : Strings.Core_Pending,
            remoteSnap is null ? null : (remoteSnap.IsCompleted ? Strings.Core_Completed : Strings.Core_Pending));

        ContactAuditSnapshot.AddDiff(list, Strings.Core_FieldNotes,
            baseSnap is null ? Strings.Common_EmptyParen : Txt(baseSnap.Notes),
            Txt(localSnap.Notes),
            remoteSnap is null ? null : Txt(remoteSnap.Notes));

        return list;
    }

    private static string FormatDue(DateOnly? d) =>
        d.HasValue ? d.Value.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) : Strings.Core_NoDueDateParen;

    private static string Txt(string? v) => string.IsNullOrWhiteSpace(v) ? Strings.Common_EmptyParen : v.Trim();
}

public sealed record SyncFieldDiff(
    string FieldName,
    string BaseValue,
    string LocalValue,
    string? RemoteValue,
    bool IsChangedLocal,
    bool IsChangedRemote,
    bool IsConflictingPoint);

public sealed record SyncAuditEntry(
    Guid EntityId,
    Guid ConnectedAccountId,
    string AccountEmail,
    SyncAuditDomainKind Domain,
    string DomainLabel,
    string Title,
    string Subtitle,
    SyncAuditItemState State,
    string StateLabel,
    string ReasonExplanation,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? LastSyncedAtUtc,
    IReadOnlyList<SyncFieldDiff> FieldDiffs,
    bool CanRevertToGoogleBase,
    bool CanKeepLocalOnly,
    Guid? DeletionOperationId = null,
    bool CanCancelDeletion = false)
{
    public bool IsConflict => State == SyncAuditItemState.Conflict;
    public bool IsStandardConflict => IsConflict && !IsRecordDeletion;
    public bool IsReadyToPush => State is SyncAuditItemState.PendingCreate or SyncAuditItemState.PendingUpdate or SyncAuditItemState.PendingDelete;
    public bool IsRecordDeletion => DeletionOperationId.HasValue;
    public bool IsOrdinaryReadyToPush => IsReadyToPush && !IsRecordDeletion;
    public bool HasFieldDiffs => FieldDiffs.Count > 0;
}

public sealed record SyncModulePublicSummary(
    SyncAuditDomainKind Domain,
    string ModuleName,
    string ActiveAccountsLabel,
    int PendingCreateCount,
    int PendingUpdateCount,
    int PendingDeleteCount,
    int TotalReadyToPush,
    int ConflictCount,
    int SyncedCount,
    bool IsServiceEnabled);

public sealed record SyncAuditOverview(
    int TotalReadyToPush,
    int TotalConflicts,
    int TotalSynced,
    bool HasConnectedAccounts,
    bool IsSyncBlocked,
    string? BlockReason,
    string LastGlobalSyncSummary,
    IReadOnlyList<SyncModulePublicSummary> ModuleRows,
    IReadOnlyList<SyncAuditEntry> Entries);
