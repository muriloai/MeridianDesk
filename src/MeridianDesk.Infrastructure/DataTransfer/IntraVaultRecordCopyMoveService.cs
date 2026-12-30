using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Focus;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.DataTransfer;

/// <summary>
/// Performs explicit Copy or Move of records between owners (Local <-> Google, Google A <-> Google B)
/// inside the same vault. Always generates fresh local identities and strips remote ETags/provenances so
/// neither source nor destination shares external sync state. In Move mode, verifies destination persistence
/// inside a single transaction before removing the source.
/// </summary>
public sealed class IntraVaultRecordCopyMoveService(TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public async Task<IntraVaultCopyMoveResult> TransferAsync(
        MeridianDeskDbContext db,
        AppDomainCategory domain,
        Guid sourceRecordId,
        Guid? destinationOwnerAccountId,
        RecordTransferMode mode,
        CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        Guid? newId;
        switch (domain)
        {
            case AppDomainCategory.Contacts:
                newId = await TransferContactAsync(db, sourceRecordId, destinationOwnerAccountId, mode, now, cancellationToken);
                break;
            case AppDomainCategory.Calendar:
                newId = await TransferEventAsync(db, sourceRecordId, destinationOwnerAccountId, mode, now, cancellationToken);
                break;
            case AppDomainCategory.Tasks:
                newId = await TransferTaskAsync(db, sourceRecordId, destinationOwnerAccountId, mode, now, cancellationToken);
                break;
            case AppDomainCategory.Notes:
                newId = await TransferNoteAsync(db, sourceRecordId, destinationOwnerAccountId, mode, now, cancellationToken);
                break;
            case AppDomainCategory.Finance:
                newId = await TransferPurchaseAsync(db, sourceRecordId, destinationOwnerAccountId, mode, now, cancellationToken);
                break;
            case AppDomainCategory.Subscriptions:
                newId = await TransferSubscriptionAsync(db, sourceRecordId, destinationOwnerAccountId, mode, now, cancellationToken);
                break;
            case AppDomainCategory.Focus:
                newId = await TransferFocusSegmentAsync(db, sourceRecordId, destinationOwnerAccountId, mode, now, cancellationToken);
                break;
            default:
                return new IntraVaultCopyMoveResult(false, mode, domain, sourceRecordId, null, "Unsupported domain.");
        }

        if (!newId.HasValue)
            return new IntraVaultCopyMoveResult(false, mode, domain, sourceRecordId, null, "Source record not found or destination equals source.");

        await tx.CommitAsync(cancellationToken);
        return new IntraVaultCopyMoveResult(true, mode, domain, sourceRecordId, newId.Value);
    }

    private static async Task<Guid?> TransferContactAsync(
        MeridianDeskDbContext db, Guid sourceId, Guid? destOwnerId, RecordTransferMode mode, DateTimeOffset now, CancellationToken ct)
    {
        var src = await db.People
            .Include(p => p.Phones)
            .Include(p => p.Emails)
            .Include(p => p.Addresses)
            .Include(p => p.SocialProfiles)
            .FirstOrDefaultAsync(p => p.Id == sourceId, ct);
        if (src is null || (mode == RecordTransferMode.Move && src.OwnerAccountId == destOwnerId))
            return null;

        var clone = new Person
        {
            Id = Guid.NewGuid(),
            OwnerAccountId = destOwnerId,
            FullName = src.FullName,
            Nickname = src.Nickname,
            BirthdayMonth = src.BirthdayMonth,
            BirthdayDay = src.BirthdayDay,
            BirthdayYear = src.BirthdayYear,
            MuteBirthdays = src.MuteBirthdays,
            ExcludeFromGoogleSync = src.ExcludeFromGoogleSync,
            Notes = src.Notes,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        foreach (var p in src.Phones)
            clone.Phones.Add(new PersonPhone { Id = Guid.NewGuid(), PersonId = clone.Id, RawNumber = p.RawNumber, NormalizedE164 = p.NormalizedE164, Label = p.Label, IsWhatsApp = p.IsWhatsApp, NeedsRegionCorrection = p.NeedsRegionCorrection });
        foreach (var e in src.Emails)
            clone.Emails.Add(new PersonEmail { Id = Guid.NewGuid(), PersonId = clone.Id, Email = e.Email, NormalizedEmail = e.NormalizedEmail, Label = e.Label });
        foreach (var a in src.Addresses)
            clone.Addresses.Add(new PersonAddress { Id = Guid.NewGuid(), PersonId = clone.Id, AddressText = a.AddressText, Label = a.Label });
        foreach (var s in src.SocialProfiles)
            clone.SocialProfiles.Add(new PersonSocialProfile { Id = Guid.NewGuid(), PersonId = clone.Id, Platform = s.Platform, HandleOrUrl = s.HandleOrUrl, ExternalId = s.ExternalId });

        db.People.Add(clone);
        await db.SaveChangesAsync(ct);

        if (mode == RecordTransferMode.Move)
        {
            var persisted = await db.People.AsNoTracking().AnyAsync(p => p.Id == clone.Id, ct);
            if (!persisted) return null;
            db.People.Remove(src);
            await db.SaveChangesAsync(ct);
        }

        return clone.Id;
    }

    private static async Task<Guid?> TransferEventAsync(
        MeridianDeskDbContext db, Guid sourceId, Guid? destOwnerId, RecordTransferMode mode, DateTimeOffset now, CancellationToken ct)
    {
        var src = await db.ScheduleEvents.FirstOrDefaultAsync(e => e.Id == sourceId, ct);
        if (src is null || (mode == RecordTransferMode.Move && src.OwnerAccountId == destOwnerId))
            return null;

        Guid? destCalId = await db.CalendarSources.AsNoTracking()
            .Where(c => c.ConnectedAccountId == destOwnerId)
            .OrderByDescending(c => c.IsDefault)
            .Select(c => (Guid?)c.Id)
            .FirstOrDefaultAsync(ct);

        var clone = new ScheduleEvent
        {
            Id = Guid.NewGuid(),
            OwnerAccountId = destOwnerId,
            CalendarSourceId = destCalId,
            Title = src.Title,
            Description = src.Description,
            Location = src.Location,
            StartAtUtc = src.StartAtUtc,
            EndAtUtc = src.EndAtUtc,
            TimeZoneId = src.TimeZoneId,
            IsAllDay = src.IsAllDay,
            AllDayStartDate = src.AllDayStartDate,
            AllDayEndDate = src.AllDayEndDate,
            IsCancelled = src.IsCancelled,
            SyncState = destOwnerId.HasValue ? SyncState.Pending : SyncState.Synced,
            UpdatedAtUtc = now
        };

        db.ScheduleEvents.Add(clone);
        await db.SaveChangesAsync(ct);

        if (mode == RecordTransferMode.Move)
        {
            if (!await db.ScheduleEvents.AsNoTracking().AnyAsync(e => e.Id == clone.Id, ct)) return null;
            db.ScheduleEvents.Remove(src);
            await db.SaveChangesAsync(ct);
        }

        return clone.Id;
    }

    private static async Task<Guid?> TransferTaskAsync(
        MeridianDeskDbContext db, Guid sourceId, Guid? destOwnerId, RecordTransferMode mode, DateTimeOffset now, CancellationToken ct)
    {
        var src = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == sourceId, ct);
        if (src is null || (mode == RecordTransferMode.Move && src.OwnerAccountId == destOwnerId))
            return null;

        Guid? destListId = await db.TaskListSources.AsNoTracking()
            .Where(l => l.ConnectedAccountId == destOwnerId)
            .OrderByDescending(l => l.IsDefault)
            .Select(l => (Guid?)l.Id)
            .FirstOrDefaultAsync(ct);

        var clone = new TodoTask
        {
            Id = Guid.NewGuid(),
            OwnerAccountId = destOwnerId,
            TaskListSourceId = destListId,
            ListName = src.ListName,
            Title = src.Title,
            Notes = src.Notes,
            DueDate = src.DueDate,
            LocalReminderTime = src.LocalReminderTime,
            IsStarred = src.IsStarred,
            Recurrence = src.Recurrence,
            SubtasksJson = src.SubtasksJson,
            IsCompleted = src.IsCompleted,
            CompletedAtUtc = src.CompletedAtUtc,
            SyncState = destOwnerId.HasValue ? SyncState.Pending : SyncState.Synced,
            UpdatedAtUtc = now
        };

        db.TodoTasks.Add(clone);
        await db.SaveChangesAsync(ct);

        if (mode == RecordTransferMode.Move)
        {
            if (!await db.TodoTasks.AsNoTracking().AnyAsync(t => t.Id == clone.Id, ct)) return null;
            db.TodoTasks.Remove(src);
            await db.SaveChangesAsync(ct);
        }

        return clone.Id;
    }

    private static async Task<Guid?> TransferNoteAsync(
        MeridianDeskDbContext db, Guid sourceId, Guid? destOwnerId, RecordTransferMode mode, DateTimeOffset now, CancellationToken ct)
    {
        var src = await db.Notes.FirstOrDefaultAsync(n => n.Id == sourceId, ct);
        if (src is null || (mode == RecordTransferMode.Move && src.OwnerAccountId == destOwnerId))
            return null;

        Guid? destGroupId = null;
        if (src.GroupId.HasValue)
        {
            var srcGroup = await db.NoteGroups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == src.GroupId.Value, ct);
            if (srcGroup is not null)
            {
                var destGroup = await db.NoteGroups.FirstOrDefaultAsync(
                    g => g.OwnerAccountId == destOwnerId && g.Name == srcGroup.Name, ct);
                if (destGroup is null)
                {
                    destGroup = new NoteGroup { OwnerAccountId = destOwnerId, Name = srcGroup.Name, SortOrder = srcGroup.SortOrder };
                    db.NoteGroups.Add(destGroup);
                    await db.SaveChangesAsync(ct);
                }
                destGroupId = destGroup.Id;
            }
        }

        var clone = new NoteItem
        {
            Id = Guid.NewGuid(),
            OwnerAccountId = destOwnerId,
            GroupId = destGroupId,
            Title = src.Title,
            Body = src.Body,
            SortOrder = src.SortOrder,
            ExcludeFromGoogleSync = src.ExcludeFromGoogleSync,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        db.Notes.Add(clone);
        await db.SaveChangesAsync(ct);

        if (mode == RecordTransferMode.Move)
        {
            if (!await db.Notes.AsNoTracking().AnyAsync(n => n.Id == clone.Id, ct)) return null;
            db.Notes.Remove(src);
            await db.SaveChangesAsync(ct);
        }

        return clone.Id;
    }

    private static async Task<Guid?> TransferPurchaseAsync(
        MeridianDeskDbContext db, Guid sourceId, Guid? destOwnerId, RecordTransferMode mode, DateTimeOffset now, CancellationToken ct)
    {
        var src = await db.Purchases.FirstOrDefaultAsync(p => p.Id == sourceId, ct);
        if (src is null || (mode == RecordTransferMode.Move && src.OwnerAccountId == destOwnerId))
            return null;

        var srcAcc = await db.PaymentAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == src.PaymentAccountId, ct);
        var accName = srcAcc?.Name ?? "Imported Account";
        var destAcc = await db.PaymentAccounts.FirstOrDefaultAsync(
            a => a.OwnerAccountId == destOwnerId && a.Name == accName, ct);
        if (destAcc is null)
        {
            destAcc = new PaymentAccount
            {
                OwnerAccountId = destOwnerId,
                Name = accName,
                Kind = srcAcc?.Kind ?? PaymentAccountKind.StandaloneAccount,
                DueDayOfMonth = srcAcc?.DueDayOfMonth ?? 10,
                ClosingRuleKind = srcAcc?.ClosingRuleKind ?? ClosingRuleKind.DaysBeforeDueDate,
                ClosingDayOrOffset = srcAcc?.ClosingDayOrOffset ?? 7,
                ClosingDayBehavior = srcAcc?.ClosingDayBehavior ?? ClosingDayPurchaseRule.NextCycle
            };
            db.PaymentAccounts.Add(destAcc);
            await db.SaveChangesAsync(ct);
        }

        var clone = new Purchase
        {
            Id = Guid.NewGuid(),
            OwnerAccountId = destOwnerId,
            PaymentAccountId = destAcc.Id,
            Description = src.Description,
            VendorName = src.VendorName,
            TotalAmountCents = src.TotalAmountCents,
            PurchaseDate = src.PurchaseDate,
            Modality = src.Modality,
            InstallmentCount = src.InstallmentCount,
            RecurrenceUnit = src.RecurrenceUnit,
            RecurrenceInterval = src.RecurrenceInterval,
            RecurrenceEndDate = src.RecurrenceEndDate,
            ExcludeFromGoogleSync = src.ExcludeFromGoogleSync,
            CreatedAtUtc = now
        };
        db.Purchases.Add(clone);

        var srcObligations = await db.FinancialObligations.Where(o => o.PurchaseId == src.Id).ToListAsync(ct);
        foreach (var ob in srcObligations)
        {
            db.FinancialObligations.Add(new FinancialObligation
            {
                Id = Guid.NewGuid(),
                OwnerAccountId = destOwnerId,
                PurchaseId = clone.Id,
                PaymentAccountId = destAcc.Id,
                StableKey = $"{clone.Id:N}-{ob.InstallmentNumber}",
                Description = ob.Description,
                VendorName = ob.VendorName,
                InstallmentNumber = ob.InstallmentNumber,
                TotalInstallments = ob.TotalInstallments,
                CycleClosingDate = ob.CycleClosingDate,
                DueDate = ob.DueDate,
                InvoiceReferenceMonth = ob.InvoiceReferenceMonth,
                IsProjectedDate = ob.IsProjectedDate,
                IsCycleConfirmed = ob.IsCycleConfirmed,
                AmountCents = ob.AmountCents,
                PaidAmountCents = ob.PaidAmountCents,
                IsCancelled = ob.IsCancelled,
                UpdatedAtUtc = now
            });
        }

        await db.SaveChangesAsync(ct);

        if (mode == RecordTransferMode.Move)
        {
            if (!await db.Purchases.AsNoTracking().AnyAsync(p => p.Id == clone.Id, ct)) return null;
            db.FinancialObligations.RemoveRange(srcObligations);
            db.Purchases.Remove(src);
            await db.SaveChangesAsync(ct);
        }

        return clone.Id;
    }

    private static async Task<Guid?> TransferSubscriptionAsync(
        MeridianDeskDbContext db, Guid sourceId, Guid? destOwnerId, RecordTransferMode mode, DateTimeOffset now, CancellationToken ct)
    {
        var src = await db.Subscriptions.Include(s => s.History).FirstOrDefaultAsync(s => s.Id == sourceId, ct);
        if (src is null || (mode == RecordTransferMode.Move && src.OwnerAccountId == destOwnerId))
            return null;

        var clone = new SubscriptionItem
        {
            Id = Guid.NewGuid(),
            OwnerAccountId = destOwnerId,
            ServiceName = src.ServiceName,
            PaidBy = src.PaidBy,
            IsPaidBySelf = src.IsPaidBySelf,
            InformativeAmountCents = src.InformativeAmountCents,
            NextRenewalDate = src.NextRenewalDate,
            PeriodUnit = src.PeriodUnit,
            PeriodInterval = src.PeriodInterval,
            LeadDays = src.LeadDays,
            ReminderOffsetsDaysJson = src.ReminderOffsetsDaysJson,
            IsActive = src.IsActive,
            ExcludeFromGoogleSync = src.ExcludeFromGoogleSync,
            UpdatedAtUtc = now
        };
        foreach (var h in src.History)
        {
            clone.History.Add(new SubscriptionNote
            {
                Id = Guid.NewGuid(),
                OwnerAccountId = destOwnerId,
                SubscriptionItemId = clone.Id,
                EntryDate = h.EntryDate,
                Content = h.Content,
                CreatedAtUtc = h.CreatedAtUtc
            });
        }

        db.Subscriptions.Add(clone);
        await db.SaveChangesAsync(ct);

        if (mode == RecordTransferMode.Move)
        {
            if (!await db.Subscriptions.AsNoTracking().AnyAsync(s => s.Id == clone.Id, ct)) return null;
            db.Subscriptions.Remove(src);
            await db.SaveChangesAsync(ct);
        }

        return clone.Id;
    }

    private static async Task<Guid?> TransferFocusSegmentAsync(
        MeridianDeskDbContext db, Guid sourceId, Guid? destOwnerId, RecordTransferMode mode, DateTimeOffset now, CancellationToken ct)
    {
        var src = await db.FocusTimeSegments.FirstOrDefaultAsync(f => f.Id == sourceId, ct);
        if (src is null || (mode == RecordTransferMode.Move && src.OwnerAccountId == destOwnerId))
            return null;

        var clone = new FocusTimeSegment
        {
            Id = Guid.NewGuid(),
            OwnerAccountId = destOwnerId,
            TaskTitle = src.TaskTitle,
            StartedAtUtc = src.StartedAtUtc,
            EndedAtUtc = src.EndedAtUtc,
            ElapsedTicks = src.ElapsedTicks,
            IsAdjustment = src.IsAdjustment,
            ExcludeFromGoogleSync = src.ExcludeFromGoogleSync,
            UpdatedAtUtc = now,
            SyncState = destOwnerId.HasValue ? SyncState.Pending : SyncState.Synced
        };

        db.FocusTimeSegments.Add(clone);
        await db.SaveChangesAsync(ct);

        if (mode == RecordTransferMode.Move)
        {
            if (!await db.FocusTimeSegments.AsNoTracking().AnyAsync(f => f.Id == clone.Id, ct)) return null;
            db.FocusTimeSegments.Remove(src);
            await db.SaveChangesAsync(ct);
        }

        return clone.Id;
    }
}
