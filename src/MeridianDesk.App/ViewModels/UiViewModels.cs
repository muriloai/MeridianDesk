using MeridianDesk.Core.Schedule;

namespace MeridianDesk.App.ViewModels;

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
    NoteForm = 9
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
