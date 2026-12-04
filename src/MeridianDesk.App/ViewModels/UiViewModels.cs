using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Google;

namespace MeridianDesk.App.ViewModels;

public sealed record ContactSearchModeOption(ContactSearchMatchMode Mode, string Label);

public sealed record SubscriptionBillingOption(
    string Key,
    string Label,
    RecurrenceUnit Unit,
    int Interval,
    bool IsCustom = false);

public sealed record RecurrenceUnitOption(RecurrenceUnit Unit, string Label);

public sealed record OwnerChoice(OwnerContext Context, string Label)
{
    public Guid? AccountId => Context.Kind == OwnerContextKind.Account ? Context.AccountId : null;
    public bool IsAll => Context.Kind == OwnerContextKind.All;
    public OwnerSelection Selection => AccountId is Guid id ? OwnerSelection.ForAccount(id) : OwnerSelection.Local;
}

public sealed record OwnerContainerChoice(Guid Id, string Label);
public sealed record TransferModeOption(string Key, string Label);

public sealed partial class OwnerFilterChoice : ObservableObject
{
    public OwnerFilterChoice(Guid? accountId, string label) { AccountId = accountId; Label = label; }
    public Guid? AccountId { get; }
    public string Label { get; }
    [ObservableProperty] private bool _isSelected;
}

public sealed partial class CalendarFilterChoice : ObservableObject
{
    public CalendarFilterChoice(Guid id, string label, Guid? ownerAccountId)
    {
        Id = id;
        Label = label;
        OwnerAccountId = ownerAccountId;
    }

    public Guid Id { get; }
    public string Label { get; }
    public Guid? OwnerAccountId { get; }
    [ObservableProperty] private bool _isSelected;
}

public sealed partial class PersonEmailDraft : ObservableObject
{
    [ObservableProperty] private string _label = "Pessoal";
    [ObservableProperty] private string _email = string.Empty;
}

public sealed partial class PersonAddressDraft : ObservableObject
{
    [ObservableProperty] private string _label = "Casa";
    [ObservableProperty] private string _addressText = string.Empty;
}

public sealed partial class PersonSocialProfileDraft : ObservableObject
{
    [ObservableProperty] private string _platform = "Instagram";
    [ObservableProperty] private string _handleOrUrl = string.Empty;
}

public sealed record AlertHistoryDisplayItem(
    Guid HistoryEntryId,
    Guid AlertItemId,
    AlertSourceKind SourceKind,
    string AlertTitle,
    string ActionLabel,
    string DetailsText,
    DateTimeOffset OccurredAtUtc,
    bool CanRestore);

public sealed record ChangeHistoryDisplayItem(
    ChangeHistoryEntry Entry,
    string OwnerLabel,
    string RecordLabel,
    string ChangeLabel,
    string SnapshotText);

public sealed record TransferOperationDisplayItem(
    MeridianDesk.Core.Sync.RecordTransferOperation Operation,
    string RecordLabel,
    string SourceOwnerLabel,
    string DestinationOwnerLabel,
    string StateLabel,
    string StatusText,
    string CurrentRecordJson,
    bool CanResume,
    bool CanCancel,
    bool CanCopyCurrentData);

public sealed partial class PrivateVaultRecordConflictChoice : ObservableObject
{
    public PrivateVaultRecordConflictChoice(GooglePrivateVaultRecordConflict record)
    {
        Record = record;
        Variants = new ObservableCollection<GooglePrivateVaultConflictVariant>(record.Variants);
        SelectedVariant = Variants.FirstOrDefault();
    }

    public GooglePrivateVaultRecordConflict Record { get; }
    public ObservableCollection<GooglePrivateVaultConflictVariant> Variants { get; }
    [ObservableProperty] private GooglePrivateVaultConflictVariant? _selectedVariant;
}

public sealed record TaskRecurrenceOption(TaskRecurrenceKind Kind, string Label);

public sealed partial class TodoSubtaskDraft : ObservableObject
{
    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private bool _isDone;
}

public sealed partial class PersonPhoneDraft : ObservableObject
{
    [ObservableProperty] private string _label = "Celular";
    [ObservableProperty] private string _number = string.Empty;
    [ObservableProperty] private bool _isWhatsApp = true;

    partial void OnLabelChanged(string value)
    {
        if (string.Equals(value, "Fixo", StringComparison.OrdinalIgnoreCase))
        {
            IsWhatsApp = false;
        }
        else if (string.Equals(value, "Celular", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(Number))
        {
            IsWhatsApp = true;
        }
    }
}

public enum GoogleContactSyncStatus
{
    Synced = 0,
    UnsyncedNew = 1,
    UnsyncedModified = 2,
    Conflict = 3
}

public sealed record GoogleContactSyncItem(
    Guid PersonId,
    string FullName,
    string ContactSummary,
    GoogleContactSyncStatus Status,
    string StatusLabel,
    string OriginLabel,
    string DetailText,
    bool CanSync);

public enum ActiveModalKind
{
    None = 0,
    PersonForm = 1,
    TaskForm = 2,
    EventForm = 3,
    PurchaseForm = 4,
    AccountForm = 5,
    BalanceIncomeForm = 6,
    SubscriptionForm = 7,
    NoteGroupForm = 8,
    NoteForm = 9,
    ConfirmRemoveAlert = 10,
    ConfirmAction = 11,
    TransferOwner = 12
}

public sealed record CalendarDayCell(
    DateOnly Date,
    string DayNumberText,
    bool IsCurrentMonth,
    bool IsToday,
    bool IsSelected,
    IReadOnlyList<ScheduleEvent> Events,
    int OverflowCount)
{
    public IReadOnlyList<ScheduleEvent> VisibleEvents { get; } = Events.Take(2).ToList();
    public bool HasOverflow => OverflowCount > 0;
    public string OverflowLabel => $"+{OverflowCount} mais";
}

public sealed record FinanceCashFlowDayBar(
    DateOnly Date,
    string DayLabel,
    long OutflowCents,
    long InflowCents,
    long RunningBalanceCents,
    double OutflowBarHeight,
    double InflowBarHeight,
    bool IsDeficit,
    bool HasActivity,
    bool HasOutflow,
    bool HasInflow,
    string TooltipText);
