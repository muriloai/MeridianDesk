using System.Globalization;
using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Settings;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Alerts;

public sealed class AlertEngineService(
    IVaultSession vaultSession,
    TimeProvider timeProvider,
    INotificationChannel? notificationChannel = null,
    IContextService? contexts = null,
    AccountOperationCoordinator? accountCoordinator = null,
    RecordMutationCoordinator? mutationCoordinator = null)
{
    private readonly AccountOperationCoordinator _accountCoordinator = accountCoordinator ?? new AccountOperationCoordinator();
    private readonly RecordMutationCoordinator _mutationCoordinator = mutationCoordinator ?? new RecordMutationCoordinator();
    private OwnerContext Scope => contexts?.CurrentContext ?? OwnerContext.Local;
    public async Task<IReadOnlyList<AlertItem>> ReconcileAndDeliverAsync(
        bool deliverExternal = true,
        CancellationToken cancellationToken = default)
    {
        var nowUtc = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();
        var settings = await db.Settings.FirstOrDefaultAsync(cancellationToken) ?? new VaultSettings();
        var tz = settings.ResolveTimeZone();
        var localNow = TimeZoneInfo.ConvertTime(nowUtc, tz);
        var today = DateOnly.FromDateTime(localNow.DateTime);

        var existingAlerts = await db.AlertItems.InContext(Scope).ToDictionaryAsync(a => a.StableKey, cancellationToken);
        var newAlertsToDeliver = new List<AlertItem>();

        // 1. Birthdays (check yesterday, today, and lead window across year boundaries)
        var people = await db.People.InContext(Scope).AsNoTracking().ToListAsync(cancellationToken);
        foreach (var person in people)
        {
            if (person.MuteBirthdays)
            {
                foreach (var active in existingAlerts.Values.Where(a =>
                    a.SourceKind == AlertSourceKind.Birthday &&
                    a.SourceEntityId == person.Id &&
                    a.Status == AlertStatus.Active))
                {
                    active.Status = AlertStatus.CompletedBySource;
                    active.RemovalReason = MeridianDesk.Core.Resources.Strings.Alert_BirthdaysMutedForContact;
                    active.UpdatedAtUtc = nowUtc;
                    db.AlertHistoryEntries.Add(new AlertHistoryEntry
                    {
                        AlertItemId = active.Id,
                        StableKey = active.StableKey,
                        Action = AlertHistoryAction.SourceCompletedOrCancelled,
                        Details = active.RemovalReason,
                        OccurredAtUtc = nowUtc
                    });
                }
                continue;
            }

            if (!person.BirthdayMonth.HasValue || !person.BirthdayDay.HasValue)
            {
                continue;
            }

            var candidateYears = new[] { today.Year - 1, today.Year, today.Year + 1 }.Distinct();
            foreach (var year in candidateYears)
            {
                var bdayDate = DomainPrimitives.ResolveBirthdayForYear(
                    person.BirthdayMonth.Value,
                    person.BirthdayDay.Value,
                    year);

                if (bdayDate < today.AddDays(-1) || bdayDate > today.AddDays(settings.BirthdayLeadDays))
                {
                    continue;
                }

                var key = $"birthday:{person.Id:N}:{year}";
                var subtitle = bdayDate == today
                    ? MeridianDesk.Core.Resources.Strings.Alert_BirthdayToday
                    : bdayDate == today.AddDays(-1)
                        ? MeridianDesk.Core.Resources.Strings.Alert_BirthdayYesterday
                        : MeridianDesk.Core.Resources.Strings.Format(MeridianDesk.Core.Resources.Strings.Alert_BirthdayOnDate, bdayDate);

                UpsertAlert(db, existingAlerts, newAlertsToDeliver, key, AlertSourceKind.Birthday,
                    person.Id, null, MeridianDesk.Core.Resources.Strings.Format(MeridianDesk.Core.Resources.Strings.Alert_BirthdayTitleFormat, person.FullName), subtitle, bdayDate, null, nowUtc, person.OwnerAccountId);
            }
        }

        // 2. Schedule events
        var events = await db.ScheduleEvents.InContext(Scope).AsNoTracking().ToListAsync(cancellationToken);
        foreach (var ev in events)
        {
            var evDate = ev.IsAllDay && ev.AllDayStartDate.HasValue
                ? ev.AllDayStartDate.Value
                : DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(ev.StartAtUtc, tz).DateTime);

            var key = $"event:{ev.Id:N}:{evDate:yyyyMMdd}";
            if (ev.IsCancelled)
            {
                CompleteAlertIfActive(db, existingAlerts, key, MeridianDesk.Core.Resources.Strings.Alert_EventCancelled, nowUtc);
                continue;
            }

            var triggerAt = ev.StartAtUtc.AddMinutes(-settings.EventLeadMinutes);
            if (evDate >= today && (evDate <= today.AddDays(1) || nowUtc >= triggerAt))
            {
                UpsertAlert(db, existingAlerts, newAlertsToDeliver, key, AlertSourceKind.Event,
                    ev.Id, ev.CalendarSourceId, ev.Title,
                    ev.IsAllDay ? MeridianDesk.Core.Resources.Strings.Alert_AllDay : TimeZoneInfo.ConvertTime(ev.StartAtUtc, tz).ToString("dd/MM HH:mm"),
                    evDate, triggerAt, nowUtc, ev.OwnerAccountId);
            }
        }

        // 3. Tasks
        var tasks = await db.TodoTasks.InContext(Scope).AsNoTracking().ToListAsync(cancellationToken);
        foreach (var task in tasks)
        {
            if (!task.DueDate.HasValue)
            {
                continue;
            }

            var key = $"task:{task.Id:N}:{task.DueDate.Value:yyyyMMdd}";
            if (task.IsCompleted)
            {
                CompleteAlertIfActive(db, existingAlerts, key, MeridianDesk.Core.Resources.Strings.Alert_TaskCompleted, nowUtc);
                continue;
            }

            if (task.DueDate.Value <= today.AddDays(1))
            {
                UpsertAlert(db, existingAlerts, newAlertsToDeliver, key, AlertSourceKind.Task,
                    task.Id, task.TaskListSourceId, task.Title,
                    MeridianDesk.Core.Resources.Strings.Format(MeridianDesk.Core.Resources.Strings.Alert_TaskDueOn, task.DueDate.Value), task.DueDate.Value, null, nowUtc, task.OwnerAccountId);
            }
        }

        // 4. Financial obligations
        var obligations = await db.FinancialObligations.InContext(Scope).AsNoTracking().ToListAsync(cancellationToken);
        foreach (var ob in obligations)
        {
            var key = $"finance:{ob.Id:N}";
            if (ob.IsSettled)
            {
                CompleteAlertIfActive(db, existingAlerts, key, MeridianDesk.Core.Resources.Strings.Alert_ObligationSettledOrCancelled, nowUtc);
                continue;
            }

            if (ob.DueDate <= today.AddDays(settings.FinanceLeadDays))
            {
                UpsertAlert(db, existingAlerts, newAlertsToDeliver, key, AlertSourceKind.FinanceObligation,
                    ob.Id, ob.PaymentAccountId, ob.Description,
                    MeridianDesk.Core.Resources.Strings.Format(MeridianDesk.Core.Resources.Strings.Alert_ObligationDueFormat, DomainPrimitives.FormatBrl(ob.RemainingCents), ob.DueDate),
                    ob.DueDate, null, nowUtc, ob.OwnerAccountId);
            }
        }

        // 5. Subscriptions
        var subs = await db.Subscriptions.InContext(Scope).AsNoTracking().ToListAsync(cancellationToken);
        foreach (var sub in subs)
        {
            var prefix = $"subscription:{sub.Id:N}:{sub.NextRenewalDate:yyyyMMdd}:";
            var existingKeys = existingAlerts.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            if (!sub.IsActive)
            {
                foreach (var staleKey in existingKeys)
                    CompleteAlertIfActive(db, existingAlerts, staleKey, MeridianDesk.Core.Resources.Strings.Alert_SubscriptionInactive, nowUtc);
                continue;
            }

            int[] offsets;
            try
            { offsets = System.Text.Json.JsonSerializer.Deserialize<int[]>(sub.ReminderOffsetsDaysJson) ?? []; }
            catch (System.Text.Json.JsonException) { offsets = []; }
            if (offsets.Length == 0)
                offsets = [Math.Max(settings.SubscriptionLeadDays, sub.LeadDays)];
            offsets = offsets.Where(days => days is >= 0 and <= 365).Distinct().Order().ToArray();
            var daysUntilRenewal = sub.NextRenewalDate.DayNumber - today.DayNumber;
            var dueOffset = offsets.Where(offset => daysUntilRenewal <= offset).OrderBy(offset => offset).FirstOrDefault(-1);
            if (dueOffset < 0)
            {
                foreach (var staleKey in existingKeys)
                    CompleteAlertIfActive(db, existingAlerts, staleKey, MeridianDesk.Core.Resources.Strings.Alert_NextLeadNotReached, nowUtc);
                continue;
            }

            var key = prefix + dueOffset.ToString(CultureInfo.InvariantCulture);
            foreach (var staleKey in existingKeys.Where(existing => existing != key))
                CompleteAlertIfActive(db, existingAlerts, staleKey, MeridianDesk.Core.Resources.Strings.Alert_LeadUpdated, nowUtc);
            UpsertAlert(db, existingAlerts, newAlertsToDeliver, key, AlertSourceKind.Subscription,
                sub.Id, null, MeridianDesk.Core.Resources.Strings.Format(MeridianDesk.Core.Resources.Strings.Alert_SubscriptionTitleFormat, sub.ServiceName),
                MeridianDesk.Core.Resources.Strings.Format(MeridianDesk.Core.Resources.Strings.Alert_SubscriptionSubtitleFormat, sub.NextRenewalDate, sub.PaidBy, dueOffset),
                sub.NextRenewalDate, null, nowUtc, sub.OwnerAccountId);
        }

        // Persist occurrences before external delivery
        await db.SaveChangesAsync(cancellationToken);

        if (deliverExternal && notificationChannel is not null)
        {
            foreach (var alert in newAlertsToDeliver.Where(a => a.Status == AlertStatus.Active))
            {
                if (settings.WindowsNotificationsEnabled && !alert.DeliveredWindows)
                {
                    await notificationChannel.DeliverWindowsNotificationAsync(
                        alert, settings.GenericExternalNotifications, cancellationToken);
                    alert.DeliveredWindows = true;
                    db.AlertHistoryEntries.Add(new AlertHistoryEntry
                    {
                        AlertItemId = alert.Id,
                        StableKey = alert.StableKey,
                        Action = AlertHistoryAction.DeliveredWindows,
                        Details = MeridianDesk.Core.Resources.Strings.Format(MeridianDesk.Core.Resources.Strings.Alert_WindowsNotifSent, alert.Title),
                        OccurredAtUtc = timeProvider.GetUtcNow()
                    });
                }

                // Avoid flooding floating banner with stale items from past days
                if (settings.FloatingBannerEnabled && !alert.DeliveredBanner && alert.OccurrenceDate >= today)
                {
                    await notificationChannel.DeliverFloatingBannerAsync(
                        alert, settings.GenericExternalNotifications, cancellationToken);
                    alert.DeliveredBanner = true;
                    db.AlertHistoryEntries.Add(new AlertHistoryEntry
                    {
                        AlertItemId = alert.Id,
                        StableKey = alert.StableKey,
                        Action = AlertHistoryAction.DeliveredBanner,
                        Details = MeridianDesk.Core.Resources.Strings.Format(MeridianDesk.Core.Resources.Strings.Alert_BannerDisplayed, alert.Title),
                        OccurredAtUtc = timeProvider.GetUtcNow()
                    });
                }
            }

            await db.SaveChangesAsync(cancellationToken);
        }

        return await db.AlertItems.InContext(Scope)
            .AsNoTracking()
            .Where(a => a.Status == AlertStatus.Active)
            .OrderBy(a => a.OccurrenceDate)
            .ToListAsync(cancellationToken);
    }

    public async Task DismissForOccurrenceAsync(Guid alertId, CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();
        var alert = await db.AlertItems.InContext(Scope).FirstOrDefaultAsync(a => a.Id == alertId, cancellationToken);
        if (alert is null)
            return;

        alert.Status = AlertStatus.DismissedForOccurrence;
        alert.UpdatedAtUtc = now;
        db.AlertHistoryEntries.Add(new AlertHistoryEntry
        {
            AlertItemId = alert.Id,
            StableKey = alert.StableKey,
            Action = AlertHistoryAction.DismissedOccurrence,
            Details = MeridianDesk.Core.Resources.Strings.Format(MeridianDesk.Core.Resources.Strings.Alert_SnoozedThisTime, alert.Title),
            OccurredAtUtc = now
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<Result> UndismissAsync(Guid alertId, CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();
        var settings = await db.Settings.FirstOrDefaultAsync(cancellationToken) ?? new VaultSettings();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, settings.ResolveTimeZone()).DateTime);

        var alert = await db.AlertItems.InContext(Scope).FirstOrDefaultAsync(a => a.Id == alertId, cancellationToken);
        if (alert is null)
            return Result.Fail(MeridianDesk.Core.Resources.Strings.Alert_NotFound);
        if (alert.Status == AlertStatus.Active)
        {
            return Result.Fail(MeridianDesk.Core.Resources.Strings.Alert_AlreadyActive);
        }
        if (alert.OccurrenceDate < today.AddDays(-1))
        {
            return Result.Fail(MeridianDesk.Core.Resources.Strings.Alert_NoLongerRelevant);
        }

        alert.Status = AlertStatus.Active;
        alert.RemovalReason = null;
        alert.UpdatedAtUtc = now;
        db.AlertHistoryEntries.Add(new AlertHistoryEntry
        {
            AlertItemId = alert.Id,
            StableKey = alert.StableKey,
            Action = AlertHistoryAction.Undismissed,
            Details = MeridianDesk.Core.Resources.Strings.Format(MeridianDesk.Core.Resources.Strings.Alert_Restored, alert.Title),
            OccurredAtUtc = now
        });
        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task<Result> RemoveAlertAsync(Guid alertId, string reason, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return Result.Fail(MeridianDesk.Core.Resources.Strings.Alert_ReasonRequired);
        }

        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();
        var alert = await db.AlertItems.InContext(Scope).FirstOrDefaultAsync(a => a.Id == alertId, cancellationToken);
        if (alert is null)
            return Result.Fail(MeridianDesk.Core.Resources.Strings.Alert_NotFound);

        alert.Status = AlertStatus.Removed;
        alert.RemovalReason = reason.Trim();
        alert.UpdatedAtUtc = now;
        db.AlertHistoryEntries.Add(new AlertHistoryEntry
        {
            AlertItemId = alert.Id,
            StableKey = alert.StableKey,
            Action = AlertHistoryAction.Removed,
            Details = MeridianDesk.Core.Resources.Strings.Format(MeridianDesk.Core.Resources.Strings.Alert_RemovedWithReason, reason.Trim(), alert.Title),
            OccurredAtUtc = now
        });
        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task MutePersonBirthdaysAsync(Guid personId, bool mute, CancellationToken cancellationToken = default)
    {
        await using var lease = await AcquirePersonMutationAsync(personId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();
        var person = await db.People.InContext(Scope).FirstOrDefaultAsync(p => p.Id == personId, cancellationToken);
        if (person is null)
            return;

        person.MuteBirthdays = mute;
        person.UpdatedAtUtc = now;

        if (mute)
        {
            var activeBirthdayAlerts = await db.AlertItems.InContext(Scope)
                .Where(a => a.SourceKind == AlertSourceKind.Birthday && a.SourceEntityId == personId && a.Status == AlertStatus.Active)
                .ToListAsync(cancellationToken);

            foreach (var alert in activeBirthdayAlerts)
            {
                alert.Status = AlertStatus.CompletedBySource;
                alert.RemovalReason = MeridianDesk.Core.Resources.Strings.Alert_BirthdaysDisabledOnContact;
                alert.UpdatedAtUtc = now;
                db.AlertHistoryEntries.Add(new AlertHistoryEntry
                {
                    AlertItemId = alert.Id,
                    StableKey = alert.StableKey,
                    Action = AlertHistoryAction.SourceCompletedOrCancelled,
                    Details = alert.RemovalReason,
                    OccurredAtUtc = now
                });
            }
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<IAsyncDisposable> AcquirePersonMutationAsync(Guid personId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            HashSet<Guid> expectedAccounts;
            using (var lookup = vaultSession.CreateDbContext())
            {
                var owner = await lookup.People.InContext(Scope).AsNoTracking()
                    .Where(p => p.Id == personId).Select(p => (Guid?)p.OwnerAccountId).FirstOrDefaultAsync(cancellationToken);
                var transferAccounts = await lookup.RecordTransferOperations.AsNoTracking()
                    .Where(op => op.RecordKind == TransferRecordKind.Contact && op.RecordId == personId &&
                                 op.State != TransferOperationState.Completed && op.State != TransferOperationState.Cancelled)
                    .Select(op => new { op.SourceAccountId, op.DestinationAccountId })
                    .ToListAsync(cancellationToken);
                expectedAccounts = transferAccounts.SelectMany(op => new[] { op.SourceAccountId, op.DestinationAccountId })
                    .Where(id => id.HasValue).Select(id => id!.Value).ToHashSet();
                if (owner is Guid ownerId)
                    expectedAccounts.Add(ownerId);
            }
            var accounts = await _accountCoordinator.AcquireAsync(expectedAccounts, cancellationToken);
            try
            {
                var record = await _mutationCoordinator.AcquireAsync(TransferRecordKind.Contact, personId, cancellationToken);
                using var verify = vaultSession.CreateDbContext();
                var currentOwner = await verify.People.InContext(Scope).AsNoTracking()
                    .Where(p => p.Id == personId).Select(p => (Guid?)p.OwnerAccountId).FirstOrDefaultAsync(cancellationToken);
                var currentTransferAccounts = await verify.RecordTransferOperations.AsNoTracking()
                    .Where(op => op.RecordKind == TransferRecordKind.Contact && op.RecordId == personId &&
                                 op.State != TransferOperationState.Completed && op.State != TransferOperationState.Cancelled)
                    .Select(op => new { op.SourceAccountId, op.DestinationAccountId })
                    .ToListAsync(cancellationToken);
                var currentAccounts = currentTransferAccounts.SelectMany(op => new[] { op.SourceAccountId, op.DestinationAccountId })
                    .Where(id => id.HasValue).Select(id => id!.Value).ToHashSet();
                if (currentOwner is Guid currentOwnerId)
                    currentAccounts.Add(currentOwnerId);
                if (currentAccounts.IsSubsetOf(expectedAccounts))
                    return new MutationLease(accounts, record);
                await record.DisposeAsync();
            }
            catch
            {
                await accounts.DisposeAsync();
                throw;
            }
            await accounts.DisposeAsync();
        }
        throw new UserSafeException(MeridianDesk.Core.Resources.Strings.Alert_ContactOwnerChanged);
    }

    private sealed class MutationLease(IAsyncDisposable accounts, IAsyncDisposable record) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await record.DisposeAsync();
            await accounts.DisposeAsync();
        }
    }

    public async Task<int> PurgeOperationalHistoryAsync(CancellationToken cancellationToken = default)
    {
        var cutoff = timeProvider.GetUtcNow().AddDays(-7);
        using var db = vaultSession.CreateDbContext();
        var allEntries = await db.AlertHistoryEntries.ToListAsync(cancellationToken);
        var oldEntries = allEntries.Where(h => h.OccurredAtUtc < cutoff).ToList();

        if (oldEntries.Count == 0)
            return 0;

        db.AlertHistoryEntries.RemoveRange(oldEntries);
        await db.SaveChangesAsync(cancellationToken);
        return oldEntries.Count;
    }

    private static void UpsertAlert(
        Persistence.MeridianDeskDbContext db,
        Dictionary<string, AlertItem> existing,
        List<AlertItem> deliverQueue,
        string stableKey,
        AlertSourceKind sourceKind,
        Guid sourceEntityId,
        Guid? secondaryAccountId,
        string title,
        string subtitle,
        DateOnly occurrenceDate,
        DateTimeOffset? triggerAtUtc,
        DateTimeOffset nowUtc,
        Guid? ownerAccountId = null)
    {
        if (existing.TryGetValue(stableKey, out var current))
        {
            if (current.Status == AlertStatus.Active)
            {
                current.Title = title;
                current.Subtitle = subtitle;
                current.OccurrenceDate = occurrenceDate;
                current.TriggerAtUtc = triggerAtUtc;
                current.OwnerAccountId = ownerAccountId;
                current.UpdatedAtUtc = nowUtc;
                if (!current.DeliveredWindows || !current.DeliveredBanner)
                {
                    deliverQueue.Add(current);
                }
            }
            return;
        }

        var created = new AlertItem
        {
            StableKey = stableKey,
            SourceKind = sourceKind,
            SourceEntityId = sourceEntityId,
            OwnerAccountId = ownerAccountId,
            SecondaryAccountId = secondaryAccountId,
            Title = title,
            Subtitle = subtitle,
            OccurrenceDate = occurrenceDate,
            TriggerAtUtc = triggerAtUtc,
            Status = AlertStatus.Active,
            CreatedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc
        };
        db.AlertItems.Add(created);
        existing[stableKey] = created;
        deliverQueue.Add(created);

        db.AlertHistoryEntries.Add(new AlertHistoryEntry
        {
            AlertItemId = created.Id,
            StableKey = created.StableKey,
            Action = AlertHistoryAction.Created,
            Details = title,
            OccurredAtUtc = nowUtc
        });
    }

    private static void CompleteAlertIfActive(
        Persistence.MeridianDeskDbContext db,
        Dictionary<string, AlertItem> existing,
        string stableKey,
        string reason,
        DateTimeOffset nowUtc)
    {
        if (!existing.TryGetValue(stableKey, out var current) || current.Status != AlertStatus.Active)
        {
            return;
        }

        current.Status = AlertStatus.CompletedBySource;
        current.RemovalReason = reason;
        current.UpdatedAtUtc = nowUtc;
        db.AlertHistoryEntries.Add(new AlertHistoryEntry
        {
            AlertItemId = current.Id,
            StableKey = current.StableKey,
            Action = AlertHistoryAction.SourceCompletedOrCancelled,
            Details = reason,
            OccurredAtUtc = nowUtc
        });
    }
}
