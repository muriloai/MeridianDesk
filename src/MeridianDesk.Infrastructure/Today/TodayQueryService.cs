using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Core.Settings;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Today;

public sealed record TodayBirthdayCard(
    Guid PersonId,
    string FullName,
    DateOnly BirthdayDate,
    string RelativeBadge,
    bool IsToday,
    bool IsYesterday,
    Guid? ActiveAlertId,
    Guid? OwnerAccountId = null);

public sealed record TodayAttentionItem(
    Guid SourceEntityId,
    Guid? SecondaryAccountId,
    AlertSourceKind SourceKind,
    string Title,
    string Subtitle,
    DateOnly Date,
    bool IsToday,
    bool IsOverdue,
    Guid? ActiveAlertId,
    Guid? OwnerAccountId = null);

public sealed record TodayDashboardSnapshot(
    DateOnly Today,
    DateOnly FocusedDate,
    DateOnly WeekStart,
    DateOnly WeekEnd,
    DateOnly HorizonEnd,
    int HorizonDays,
    IReadOnlyList<TodayBirthdayCard> Birthdays,
    IReadOnlyList<TodayBirthdayCard> FocusedDayBirthdays,
    IReadOnlyList<TodayAttentionItem> TodayItems,
    IReadOnlyList<TodayAttentionItem> WeekItems,
    IReadOnlyList<TodayAttentionItem> FocusedDayItems,
    IReadOnlyList<TodayAttentionItem> PeriodItems);

public sealed class TodayQueryService(IVaultSession vaultSession, TimeProvider timeProvider, IContextService? contexts = null)
{
    private OwnerContext Scope => contexts?.CurrentContext ?? OwnerContext.Local;
    public Task<TodayDashboardSnapshot> BuildSnapshotAsync(CancellationToken cancellationToken = default) =>
        BuildSnapshotAsync(null, cancellationToken);

    public async Task<TodayDashboardSnapshot> BuildSnapshotAsync(
        DateOnly? focusedDate,
        CancellationToken cancellationToken = default)
    {
        var nowUtc = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();
        var settings = await db.Settings.AsNoTracking().FirstOrDefaultAsync(cancellationToken) ?? new VaultSettings();
        var tz = settings.ResolveTimeZone();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, tz).DateTime);
        var weekStart = DomainPrimitives.GetStartOfWeek(today, settings.FirstDayOfWeek);
        var weekEnd = weekStart.AddDays(6);

        var horizonDays = settings.TodayHorizonDays switch
        {
            15 => 15,
            30 => 30,
            _ => 7
        };

        var horizonEnd = horizonDays switch
        {
            15 => today.AddDays(14),
            30 => today.AddDays(29),
            _ => today.AddDays(6)
        };

        var minNavDate = today.AddDays(-1);
        var targetDate = focusedDate ?? today;
        if (targetDate < minNavDate)
            targetDate = minNavDate;
        if (targetDate > horizonEnd)
            targetDate = horizonEnd;

        var activeAlerts = await db.AlertItems.InContext(Scope)
            .AsNoTracking()
            .Where(a => a.Status == AlertStatus.Active)
            .ToListAsync(cancellationToken);

        var alertBySource = activeAlerts
            .GroupBy(a => (a.SourceKind, a.SourceEntityId))
            .ToDictionary(g => g.Key, g => g.First().Id);

        // Birthdays: yesterday up to horizon end
        var people = await db.People.InContext(Scope).AsNoTracking().Where(p => !p.MuteBirthdays).ToListAsync(cancellationToken);
        var birthdays = new List<TodayBirthdayCard>();
        var yesterday = today.AddDays(-1);
        var tomorrow = today.AddDays(1);
        var years = new[] { today.Year - 1, today.Year, today.Year + 1 }.Distinct().ToArray();

        foreach (var person in people)
        {
            if (!person.BirthdayMonth.HasValue || !person.BirthdayDay.HasValue)
            {
                continue;
            }

            foreach (var year in years)
            {
                var date = DomainPrimitives.ResolveBirthdayForYear(
                    person.BirthdayMonth.Value,
                    person.BirthdayDay.Value,
                    year);

                if (date < yesterday || date > horizonEnd)
                {
                    continue;
                }

                var culture = MeridianDesk.Core.Resources.Strings.Culture ?? System.Globalization.CultureInfo.CurrentUICulture;
                var badge = date == today
                    ? MeridianDesk.Core.Resources.Strings.Common_Today
                    : date == yesterday
                        ? MeridianDesk.Core.Resources.Strings.Common_Yesterday
                        : date == tomorrow
                            ? MeridianDesk.Core.Resources.Strings.Common_Tomorrow
                            : date.ToString("ddd dd/MM", culture);

                alertBySource.TryGetValue((AlertSourceKind.Birthday, person.Id), out var alertId);
                birthdays.Add(new TodayBirthdayCard(
                    person.Id,
                    person.FullName,
                    date,
                    badge,
                    date == today,
                    date == yesterday,
                    alertId == Guid.Empty ? null : alertId,
                    person.OwnerAccountId));
            }
        }

        birthdays = birthdays
            .OrderByDescending(b => b.IsToday)
            .ThenBy(b => b.BirthdayDate)
            .ThenBy(b => b.FullName)
            .ToList();

        var attentionItems = new List<TodayAttentionItem>();

        var events = await db.ScheduleEvents.InContext(Scope).AsNoTracking().Where(e => !e.IsCancelled).ToListAsync(cancellationToken);
        foreach (var ev in events)
        {
            var evDate = ev.IsAllDay && ev.AllDayStartDate.HasValue
                ? ev.AllDayStartDate.Value
                : DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(ev.StartAtUtc, tz).DateTime);

            if (evDate < yesterday || evDate > horizonEnd)
                continue;

            alertBySource.TryGetValue((AlertSourceKind.Event, ev.Id), out var alertId);
            var sub = ev.IsAllDay
                ? MeridianDesk.Core.Resources.Strings.Alert_AllDay
                : TimeZoneInfo.ConvertTime(ev.StartAtUtc, tz).ToString("HH:mm");

            attentionItems.Add(new TodayAttentionItem(
                ev.Id, ev.CalendarSourceId, AlertSourceKind.Event, ev.Title, sub, evDate, evDate == today, false,
                alertId == Guid.Empty ? null : alertId,
                ev.OwnerAccountId));
        }

        var tasks = await db.TodoTasks.InContext(Scope).AsNoTracking().Where(t => !t.IsCompleted && t.DueDate != null).ToListAsync(cancellationToken);
        foreach (var t in tasks)
        {
            var d = t.DueDate!.Value;
            if (d > horizonEnd)
                continue;

            alertBySource.TryGetValue((AlertSourceKind.Task, t.Id), out var alertId);
            var timePart = t.LocalReminderTime.HasValue ? $" · {t.LocalReminderTime.Value:HH:mm}" : string.Empty;
            var listPart = !string.IsNullOrWhiteSpace(t.ListName) ? $" · {t.ListName}" : string.Empty;
            attentionItems.Add(new TodayAttentionItem(
                t.Id, t.TaskListSourceId, AlertSourceKind.Task, t.Title,
                (d < today
                    ? MeridianDesk.Core.Resources.Strings.Format(MeridianDesk.Core.Resources.Strings.Today_OverdueDateFormat, d)
                    : MeridianDesk.Core.Resources.Strings.Format(MeridianDesk.Core.Resources.Strings.Today_DueDateFormat, d)) + timePart + listPart,
                d, d <= today, d < today, alertId == Guid.Empty ? null : alertId, t.OwnerAccountId));
        }

        var obligations = await db.FinancialObligations.InContext(Scope).AsNoTracking().Where(o => !o.IsCancelled).ToListAsync(cancellationToken);
        foreach (var ob in obligations.Where(o => !o.IsSettled))
        {
            if (ob.DueDate > horizonEnd)
                continue;

            alertBySource.TryGetValue((AlertSourceKind.FinanceObligation, ob.Id), out var alertId);
            attentionItems.Add(new TodayAttentionItem(
                ob.Id, ob.PaymentAccountId, AlertSourceKind.FinanceObligation, ob.Description,
                $"{DomainPrimitives.FormatCurrency(ob.RemainingCents)} · {ob.DueDate:dd/MM}",
                ob.DueDate, ob.DueDate <= today, ob.DueDate < today, alertId == Guid.Empty ? null : alertId, ob.OwnerAccountId));
        }

        var subs = await db.Subscriptions.InContext(Scope).AsNoTracking().Where(s => s.IsActive).ToListAsync(cancellationToken);
        foreach (var s in subs)
        {
            if (s.NextRenewalDate < today || s.NextRenewalDate > horizonEnd)
                continue;

            alertBySource.TryGetValue((AlertSourceKind.Subscription, s.Id), out var alertId);
            attentionItems.Add(new TodayAttentionItem(
                s.Id, null, AlertSourceKind.Subscription,
                MeridianDesk.Core.Resources.Strings.Format(MeridianDesk.Core.Resources.Strings.Today_RenewalFormat, s.ServiceName),
                $"{DomainPrimitives.FormatCurrency(s.InformativeAmountCents)} ({s.PaidBy})",
                s.NextRenewalDate, s.NextRenewalDate == today, false, alertId == Guid.Empty ? null : alertId, s.OwnerAccountId));
        }

        var todayList = attentionItems
            .Where(i => i.IsToday)
            .OrderByDescending(i => i.IsOverdue)
            .ThenBy(i => i.Date)
            .ToList();

        var weekList = attentionItems
            .Where(i => i.Date > today && i.Date <= today.AddDays(6))
            .OrderBy(i => i.Date)
            .ToList();

        var periodList = attentionItems
            .Where(i => i.Date >= today || i.IsOverdue)
            .OrderByDescending(i => i.IsOverdue)
            .ThenBy(i => i.Date)
            .ThenBy(i => i.SourceKind)
            .ToList();

        var focusedItems = targetDate == today
            ? todayList
            : attentionItems
                .Where(i => i.Date == targetDate)
                .OrderBy(i => i.SourceKind)
                .ThenBy(i => i.Title)
                .ToList();

        var focusedBirthdays = birthdays
            .Where(b => b.BirthdayDate == targetDate || (targetDate == today && b.IsYesterday))
            .ToList();

        return new TodayDashboardSnapshot(
            today,
            targetDate,
            weekStart,
            weekEnd,
            horizonEnd,
            horizonDays,
            birthdays,
            focusedBirthdays,
            todayList,
            weekList,
            focusedItems,
            periodList);
    }
}
