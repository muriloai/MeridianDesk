using System.Globalization;
using System.Text.Json;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Focus;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Finance;
using MeridianDesk.Infrastructure.Import;
using MeridianDesk.Infrastructure.People;
using MeridianDesk.Infrastructure.Today;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.App.ViewModels;

public partial class MainViewModel
{
    // --- People & Merge ---

    public Task SaveSelectedPersonAsync()
    {
        if (SelectedPerson is null)
            return Task.CompletedTask;
        var personId = SelectedPerson.Id;
        return _actionGate.TryRunAsync($"person:save:{personId:N}", async () =>
        {
            if (SelectedPerson is null || SelectedPerson.Id != personId)
                return;

            int? bdayDay = SelectedPerson.BirthdayDay;
            int? bdayMonth = SelectedPerson.BirthdayMonth;
            int? bdayYear = SelectedPerson.BirthdayYear;
            if (!string.IsNullOrWhiteSpace(SelectedPersonBirthdayText))
            {
                var parts = SelectedPersonBirthdayText.Trim().Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length is 2 or 3 &&
                    int.TryParse(parts[0], out var d) &&
                    int.TryParse(parts[1], out var m) &&
                    d is >= 1 and <= 31 && m is >= 1 and <= 12)
                {
                    bdayDay = d;
                    bdayMonth = m;
                    bdayYear = parts.Length == 3 && int.TryParse(parts[2], out var y) && y is >= 1900 and <= 2100 ? y : null;
                }
                else
                {
                    StatusMessage = Strings.Modal_InvalidBirthdayFormat;
                    return;
                }
            }
            else
            {
                bdayDay = null;
                bdayMonth = null;
                bdayYear = null;
            }

            await using var recordMutation = await AcquireRecordMutationAsync(TransferRecordKind.Contact, personId);
            using var db = _vaultSession.CreateDbContext();
            var person = await InActiveContext(db.People)
                .Include(p => p.Provenances)
                .FirstOrDefaultAsync(p => p.Id == personId);
            if (person is null)
                return;
            if (person.UpdatedAtUtc != SelectedPerson.UpdatedAtUtc)
            {
                StatusMessage = Strings.Mod_ContactStaleSinceLoaded;
                return;
            }

            person.FullName = SelectedPerson.FullName.Trim();
            person.Nickname = string.IsNullOrWhiteSpace(SelectedPerson.Nickname) ? null : SelectedPerson.Nickname.Trim();
            person.BirthdayDay = bdayDay;
            person.BirthdayMonth = bdayMonth;
            person.BirthdayYear = bdayYear;
            person.Notes = string.IsNullOrWhiteSpace(SelectedPerson.Notes) ? null : SelectedPerson.Notes;
            person.MuteBirthdays = SelectedPerson.MuteBirthdays;
            person.ExcludeFromGoogleSync = SelectedPerson.ExcludeFromGoogleSync;
            person.UpdatedAtUtc = _timeProvider.GetUtcNow();

            foreach (var prov in person.Provenances.Where(p => p.SourceKind == ContactSourceKind.GooglePeople))
            {
                if (prov.SyncState != SyncState.NeedsAttention)
                {
                    prov.SyncState = SyncState.Pending;
                }
            }

            await db.SaveChangesAsync();
            await LoadPeopleAsync();
            SelectedPerson = PeopleList.FirstOrDefault(p => p.Id == personId);
            await RefreshDashboardIndicatorsAsync();
            await RefreshSyncAuditIndicatorsAsync();
            StatusMessage = Strings.Format(Strings.Mod_ContactUpdatedFormat, person.FullName);
        });
    }

    [RelayCommand]
    public void RequestDeletePerson(Person? person)
    {
        var target = person ?? SelectedPerson;
        if (target is null)
            return;
        OpenConfirmActionModal(
            Strings.Mod_DeleteContactTitle,
            Strings.Format(Strings.Mod_DeleteContactBodyFormat, target.FullName),
            [
                Strings.Mod_DeleteContactBullet1,
                Strings.Mod_DeleteContactBullet2,
                Strings.Mod_DeleteContactBullet3
            ],
            Strings.Mod_DeleteContactTitle,
            isDanger: true,
            () => DeletePersonAsync(target.Id));
    }

    public async Task DeletePersonAsync(Guid personId)
    {
        var remoteDeletion = await _googleSync.BeginRecordDeletionAsync(TransferRecordKind.Contact, personId);
        if (remoteDeletion is not null)
        {
            await PresentGoogleRecordDeletionReviewAsync(remoteDeletion);
            return;
        }

        await using var recordMutation = await AcquireRecordMutationAsync(TransferRecordKind.Contact, personId);
        using var db = _vaultSession.CreateDbContext();
        var person = await InActiveContext(db.People).FirstOrDefaultAsync(p => p.Id == personId);
        if (person is null)
            return;

        var alerts = await InActiveContext(db.AlertItems)
            .Where(a => a.SourceKind == AlertSourceKind.Birthday && a.SourceEntityId == personId)
            .ToListAsync();
        if (alerts.Count > 0)
            db.AlertItems.RemoveRange(alerts);

        db.People.Remove(person);
        await db.SaveChangesAsync();
        if (SelectedPerson?.Id == personId)
            SelectedPerson = null;
        await LoadPeopleAsync();
        await RefreshDashboardIndicatorsAsync();
        StatusMessage = Strings.Format(Strings.Mod_ContactDeletedFormat, person.FullName);
    }

    public async Task ToggleMuteSelectedPersonAsync()
    {
        if (SelectedPerson is null)
            return;
        var id = SelectedPerson.Id;
        var next = !SelectedPerson.MuteBirthdays;
        await _alertEngine.MutePersonBirthdaysAsync(id, next);
        await LoadPeopleAsync();
        SelectedPerson = PeopleList.FirstOrDefault(p => p.Id == id);
        StatusMessage = next ? Strings.Mod_BirthdaysMutedStatus : Strings.Mod_BirthdaysUnmutedStatus;
    }

    [RelayCommand]
    public async Task ToggleSelectedPersonMuteBirthdaysAsync()
    {
        if (SelectedPerson is null)
            return;
        var id = SelectedPerson.Id;
        var next = SelectedPerson.MuteBirthdays;
        await _alertEngine.MutePersonBirthdaysAsync(id, next);
        await LoadPeopleAsync();
        SelectedPerson = PeopleList.FirstOrDefault(p => p.Id == id);
        await RefreshDashboardIndicatorsAsync();
        StatusMessage = next
            ? Strings.Mod_BirthdaysMutedAutoStatus
            : Strings.Mod_BirthdaysUnmutedAutoStatus;
    }

    [RelayCommand]
    public async Task ToggleSelectedPersonExcludeGoogleSyncAsync()
    {
        if (SelectedPerson is null)
            return;
        var id = SelectedPerson.Id;
        var exclude = SelectedPerson.ExcludeFromGoogleSync;
        await using var recordMutation = await AcquireRecordMutationAsync(TransferRecordKind.Contact, id);
        using var db = _vaultSession.CreateDbContext();
        var person = await InActiveContext(db.People).FirstOrDefaultAsync(p => p.Id == id);
        if (person is null)
            return;

        person.ExcludeFromGoogleSync = exclude;
        person.UpdatedAtUtc = _timeProvider.GetUtcNow();
        await db.SaveChangesAsync();
        await RefreshSyncAuditIndicatorsAsync();
        StatusMessage = exclude
            ? Strings.Mod_ContactLocalOnlyOn
            : Strings.Mod_ContactLocalOnlyOff;
    }

    public Result<Uri> TryGetSelectedWhatsAppUri()
    {
        if (SelectedPerson is null)
        {
            return Result<Uri>.Fail(Strings.Mod_SelectContact);
        }
        var phone = SelectedPerson.Phones.FirstOrDefault(p => p.IsWhatsApp) ?? SelectedPerson.Phones.FirstOrDefault();
        if (phone is null)
        {
            return Result<Uri>.Fail(Strings.Mod_ContactHasNoPhone);
        }
        if (!phone.IsWhatsApp)
        {
            phone.IsWhatsApp = true;
        }
        return PhoneNormalizer.TryBuildWhatsAppUri(phone);
    }

    public async Task EvaluateMetaImportForReviewAsync(string filePath)
    {
        var parsed = MetaExportImporter.ParseFile(filePath);
        var summary = await _importService.EvaluateImportAsync(
            parsed.FormatName, parsed.RecognizedFields, parsed.IncompatibleSections, parsed.Candidates);

        PendingImportEvaluations.Clear();
        var created = 0;
        foreach (var ev in summary.Evaluations)
        {
            if (ev.Category == ImportMatchCategory.NewPerson)
            {
                await _importService.CreateNewFromCandidateAsync(ev.Candidate);
                created++;
            }
            else if (ev.Category is ImportMatchCategory.SuggestedMatch or ImportMatchCategory.RequiresReview)
            {
                PendingImportEvaluations.Add(ev);
            }
        }

        SelectedImportEvaluation = PendingImportEvaluations.FirstOrDefault();
        ImportPreviewSummaryText =
            Strings.Format(Strings.Mod_MetaImportPreviewFormat, summary.FormatName, created, summary.ExistingLinkCount, PendingImportEvaluations.Count);
        StatusMessage = ImportPreviewSummaryText;
        await LoadPeopleAsync();
    }

    [RelayCommand]
    public Task MergeSelectedImportAsync()
    {
        if (SelectedImportEvaluation is null || SelectedImportEvaluation.MatchedPersonIds.Count == 0)
            return Task.CompletedTask;
        return _actionGate.TryRunAsync("import:review-action", async () =>
        {
            if (SelectedImportEvaluation is null || SelectedImportEvaluation.MatchedPersonIds.Count == 0)
                return;
            var targetId = SelectedImportEvaluation.MatchedPersonIds[0];
            var cand = SelectedImportEvaluation.Candidate;

            var phoneDigits = cand.Phones
                .Select(p => PhoneNormalizer.ExtractDigits(PhoneNormalizer.Normalize(p.Number).NormalizedE164 ?? p.Number))
                .ToHashSet();
            var emails = cand.Emails.Select(e => PhoneNormalizer.NormalizeEmail(e.Email)).ToHashSet();
            var addrs = cand.Addresses.Select(a => a.Address.Trim()).ToHashSet();
            var socials = cand.SocialProfiles.Select(s => s.HandleOrUrl.Trim()).ToHashSet();

            await _importService.MergeIntoExistingAsync(
                targetId,
                cand,
                new ContactMergeRequest(
                    MergeUseImportedName ? FieldMergeChoice.UseImported : FieldMergeChoice.KeepLocal,
                    FieldMergeChoice.UseImported,
                    MergeUseImportedBirthday ? FieldMergeChoice.UseImported : FieldMergeChoice.KeepLocal,
                    phoneDigits,
                    emails,
                    addrs,
                    socials,
                    AppendImportedNotes: false,
                    QueuePushToGoogle: MergeQueuePushToGoogle));

            PendingImportEvaluations.Remove(SelectedImportEvaluation);
            SelectedImportEvaluation = PendingImportEvaluations.FirstOrDefault();
            await LoadPeopleAsync();
            StatusMessage = Strings.Mod_ContactMergedPreserved;
        });
    }

    [RelayCommand]
    public Task KeepSeparateSelectedImportAsync()
    {
        if (SelectedImportEvaluation is null)
            return Task.CompletedTask;
        return _actionGate.TryRunAsync("import:review-action", async () =>
        {
            if (SelectedImportEvaluation is null)
                return;
            await _importService.KeepSeparateAsync(SelectedImportEvaluation.Candidate);
            PendingImportEvaluations.Remove(SelectedImportEvaluation);
            SelectedImportEvaluation = PendingImportEvaluations.FirstOrDefault();
            await LoadPeopleAsync();
            StatusMessage = Strings.Mod_KeptSeparatePerson;
        });
    }

    // --- Schedule & Tasks ---

    public async Task AddEventAsync(string title, DateOnly date, TimeOnly startTime, bool isAllDay)
    {
        if (string.IsNullOrWhiteSpace(title))
            return;
        var tz = Settings.ResolveTimeZone();
        var startLocal = date.ToDateTime(isAllDay ? TimeOnly.MinValue : startTime);
        var startUtc = new DateTimeOffset(startLocal, tz.GetUtcOffset(startLocal)).ToUniversalTime();
        var endUtc = isAllDay ? startUtc.AddDays(1) : startUtc.AddHours(1);

        using var db = _vaultSession.CreateDbContext();
        var ownerId = await ResolveNewRecordOwnerAsync();
        var defaultCalendar = await db.CalendarSources.AsNoTracking()
            .Where(c => c.ConnectedAccountId == ownerId && !c.IsReadOnly)
            .OrderByDescending(c => c.IsDefault)
            .ThenByDescending(c => c.IsPrimary)
            .FirstOrDefaultAsync();
        db.ScheduleEvents.Add(new ScheduleEvent
        {
            OwnerAccountId = ownerId,
            CalendarSourceId = defaultCalendar?.Id,
            SyncState = ownerId is null ? SyncState.Synced : SyncState.Pending,
            Title = title.Trim(),
            StartAtUtc = startUtc,
            EndAtUtc = endUtc,
            TimeZoneId = tz.Id,
            IsAllDay = isAllDay,
            AllDayStartDate = isAllDay ? date : null,
            AllDayEndDate = isAllDay ? date.AddDays(1) : null,
            UpdatedAtUtc = _timeProvider.GetUtcNow()
        });
        await db.SaveChangesAsync();
        await LoadScheduleAsync();
        StatusMessage = Strings.Modal_EventSaved;
    }

    [RelayCommand]
    public Task ToggleTaskCompletedAsync(Guid taskId) =>
        _actionGate.TryRunAsync($"task:toggle-done:{taskId:N}", async () =>
        {
            await using var recordMutation = await AcquireRecordMutationAsync(TransferRecordKind.Task, taskId);
            using var db = _vaultSession.CreateDbContext();
            var task = await InActiveContext(db.TodoTasks).FirstOrDefaultAsync(t => t.Id == taskId);
            if (task is null)
                return;

            var now = _timeProvider.GetUtcNow();
            var today = DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);

            if (!task.IsCompleted)
            {
                var nextDate = FocusTaskCompletion.Complete(task, now, today);
                await db.SaveChangesAsync();
                await LoadScheduleAsync();
                if (SelectedTask?.Id == taskId)
                    SelectedTask = TasksList.FirstOrDefault(t => t.Id == taskId);
                await RefreshDashboardIndicatorsAsync();
                await RefreshSyncAuditIndicatorsAsync();
                StatusMessage = nextDate is DateOnly date
                    ? Strings.Format(Strings.Mod_TaskNextOccurrenceFormat, date)
                    : Strings.Mod_TaskCompleted;
                return;
            }

            task.IsCompleted = false;
            task.CompletedAtUtc = null;
            if (!string.IsNullOrWhiteSpace(task.ExternalTaskId) && task.SyncState != SyncState.NeedsAttention)
            {
                task.SyncState = SyncState.Pending;
            }
            task.UpdatedAtUtc = now;
            await db.SaveChangesAsync();
            await LoadScheduleAsync();
            if (SelectedTask?.Id == taskId)
            {
                SelectedTask = TasksList.FirstOrDefault(t => t.Id == taskId);
            }
            await RefreshDashboardIndicatorsAsync();
            await RefreshSyncAuditIndicatorsAsync();
            StatusMessage = Strings.Mod_TaskReopened;
        });

    [RelayCommand]
    public Task ToggleTaskStarredAsync(Guid taskId) =>
        _actionGate.TryRunAsync($"task:toggle-star:{taskId:N}", async () =>
        {
            await using var recordMutation = await AcquireRecordMutationAsync(TransferRecordKind.Task, taskId);
            using var db = _vaultSession.CreateDbContext();
            var task = await InActiveContext(db.TodoTasks).FirstOrDefaultAsync(t => t.Id == taskId);
            if (task is null)
                return;

            task.IsStarred = !task.IsStarred;
            task.UpdatedAtUtc = _timeProvider.GetUtcNow();
            await db.SaveChangesAsync();
            await LoadScheduleAsync();
            if (SelectedTask?.Id == taskId)
            {
                SelectedTask = TasksList.FirstOrDefault(t => t.Id == taskId);
            }
            StatusMessage = task.IsStarred ? Strings.Mod_TaskStarred : Strings.Mod_TaskUnstarred;
        });

    [RelayCommand]
    public async Task SaveSelectedTaskAsync()
    {
        if (SelectedTask is null)
            return;
        if (string.IsNullOrWhiteSpace(SelectedTask.Title))
        {
            StatusMessage = Strings.Modal_TaskTitleRequired;
            return;
        }

        DateOnly? parsedDueDate = null;
        if (!string.IsNullOrWhiteSpace(SelectedTaskDueDateText))
        {
            if (DateOnly.TryParseExact(SelectedTaskDueDateText.Trim(), ["dd/MM/yyyy", "dd/MM", "yyyy-MM-dd"],
                DomainPrimitives.PtBrCulture, DateTimeStyles.None, out var d))
            {
                parsedDueDate = d;
            }
            else
            {
                StatusMessage = Strings.Modal_InvalidDateFormat;
                return;
            }
        }

        var id = SelectedTask.Id;
        await using var recordMutation = await AcquireRecordMutationAsync(TransferRecordKind.Task, id);
        using var db = _vaultSession.CreateDbContext();
        var task = await InActiveContext(db.TodoTasks).FirstOrDefaultAsync(t => t.Id == id);
        if (task is null)
            return;
        if (task.UpdatedAtUtc != SelectedTask.UpdatedAtUtc)
        {
            StatusMessage = Strings.Mod_TaskStaleSinceLoaded;
            return;
        }

        task.Title = SelectedTask.Title.Trim();
        task.DueDate = parsedDueDate;
        task.Notes = SelectedTask.Notes;
        if (!string.IsNullOrWhiteSpace(task.ExternalTaskId) && task.SyncState != SyncState.NeedsAttention)
        {
            task.SyncState = SyncState.Pending;
        }
        task.UpdatedAtUtc = _timeProvider.GetUtcNow();
        await db.SaveChangesAsync();

        _selectedTaskBaseline = string.Empty;
        await LoadScheduleAsync();
        SelectedTask = TasksList.FirstOrDefault(t => t.Id == id);
        ResetInlineDirtyBaselines();
        var active = await _alertEngine.ReconcileAndDeliverAsync(deliverExternal: false);
        ActiveAlertsCount = active.Count;
        ActiveAlertsBadge = active.Count > 0 ? active.Count.ToString(CultureInfo.InvariantCulture) : string.Empty;
        await RefreshSyncAuditIndicatorsAsync();
        StatusMessage = Strings.Mod_TaskUpdated;
    }

    [RelayCommand]
    public void CloseSelectedTask() => SelectedTask = null;

    [RelayCommand]
    public void RequestDeleteEvent(ScheduleEvent? ev)
    {
        if (ev is null)
            return;
        OpenConfirmActionModal(
            Strings.Mod_DeleteEventTitle,
            Strings.Format(Strings.Mod_DeleteEventBodyFormat, ev.Title),
            [
                Strings.Mod_DeleteEventBullet1,
                Strings.Mod_DeleteEventBullet2
            ],
            Strings.Mod_DeleteEventTitle,
            isDanger: true,
            () => DeleteEventAsync(ev.Id));
    }

    public async Task DeleteEventAsync(Guid eventId)
    {
        var remoteDeletion = await _googleSync.BeginRecordDeletionAsync(TransferRecordKind.Event, eventId);
        if (remoteDeletion is not null)
        {
            await PresentGoogleRecordDeletionReviewAsync(remoteDeletion);
            return;
        }

        await using var recordMutation = await AcquireRecordMutationAsync(TransferRecordKind.Event, eventId);
        var now = _timeProvider.GetUtcNow();
        using var db = _vaultSession.CreateDbContext();
        var ev = await InActiveContext(db.ScheduleEvents).FirstOrDefaultAsync(e => e.Id == eventId);
        if (ev is null)
            return;

        var alerts = await InActiveContext(db.AlertItems)
            .Where(a => a.SourceKind == AlertSourceKind.Event && a.SourceEntityId == eventId)
            .ToListAsync();
        if (alerts.Count > 0)
            db.AlertItems.RemoveRange(alerts);

        db.ScheduleEvents.Remove(ev);
        await db.SaveChangesAsync();
        if (SelectedEvent?.Id == eventId)
            SelectedEvent = null;
        await LoadScheduleAsync();
        await RefreshDashboardIndicatorsAsync();
        await RefreshSyncAuditIndicatorsAsync();
        StatusMessage = Strings.Format(Strings.Mod_EventDeletedFormat, ev.Title);
    }

    [RelayCommand]
    public void RequestDeleteTask(TodoTask? task)
    {
        var target = task ?? SelectedTask;
        if (target is null)
            return;
        OpenConfirmActionModal(
            Strings.Mod_DeleteTaskTitle,
            Strings.Format(Strings.Mod_DeleteTaskBodyFormat, target.Title),
            [
                Strings.Mod_DeleteTaskBullet1,
                Strings.Mod_DeleteTaskBullet2,
                Strings.Mod_DeleteTaskBullet3
            ],
            Strings.Mod_DeleteTaskTitle,
            isDanger: true,
            () => DeleteTaskAsync(target.Id));
    }

    public async Task DeleteTaskAsync(Guid taskId)
    {
        var remoteDeletion = await _googleSync.BeginRecordDeletionAsync(TransferRecordKind.Task, taskId);
        if (remoteDeletion is not null)
        {
            await PresentGoogleRecordDeletionReviewAsync(remoteDeletion);
            return;
        }

        await using var recordMutation = await AcquireRecordMutationAsync(TransferRecordKind.Task, taskId);
        var now = _timeProvider.GetUtcNow();
        using var db = _vaultSession.CreateDbContext();
        var task = await InActiveContext(db.TodoTasks).FirstOrDefaultAsync(t => t.Id == taskId);
        if (task is null)
            return;

        var alerts = await InActiveContext(db.AlertItems)
            .Where(a => a.SourceKind == AlertSourceKind.Task && a.SourceEntityId == taskId)
            .ToListAsync();
        if (alerts.Count > 0)
            db.AlertItems.RemoveRange(alerts);

        db.TodoTasks.Remove(task);
        await db.SaveChangesAsync();
        if (SelectedTask?.Id == taskId)
            SelectedTask = null;
        await LoadScheduleAsync();
        await RefreshDashboardIndicatorsAsync();
        await RefreshSyncAuditIndicatorsAsync();
        StatusMessage = Strings.Format(Strings.Mod_TaskDeletedFormat, task.Title);
    }

    private async Task PresentGoogleRecordDeletionReviewAsync(GoogleRecordDeletionReview? review)
    {
        if (review is null)
            return;
        await RefreshSyncAuditIndicatorsAsync();
        if (review.IsComplete)
        {
            switch (review.RecordKind)
            {
                case TransferRecordKind.Contact:
                    if (SelectedPerson?.Id == review.RecordId)
                        SelectedPerson = null;
                    await LoadPeopleAsync();
                    await RefreshDashboardIndicatorsAsync();
                    break;
                case TransferRecordKind.Event:
                case TransferRecordKind.Task:
                    if (SelectedEvent?.Id == review.RecordId)
                        SelectedEvent = null;
                    if (SelectedTask?.Id == review.RecordId)
                        SelectedTask = null;
                    await LoadScheduleAsync();
                    await RefreshDashboardIndicatorsAsync();
                    break;
            }
            StatusMessage = review.Message;
            return;
        }

        if (review.IsPending)
        {
            if (review.OperationId == Guid.Empty)
            {
                OpenNoticeModal(Strings.Mod_DeletionWaitingTransferTitle, review.Message,
                    [Strings.Mod_DeletionWaitingTransferTip]);
            }
            else
            {
                OpenNoticeModal(Strings.Mod_DeletionPendingAuditTitle, review.Message,
                [
                    Strings.Mod_DeletionPendingAuditBullet1,
                    Strings.Mod_DeletionPendingAuditBullet2
                ]);
            }
            StatusMessage = review.Message;
            return;
        }

        if (review.NeedsRestoreConfirmation)
        {
            var diffLines = review.Differences.Select(diff =>
                Strings.Format(Strings.Mod_DiffBulletFormat, diff.FieldName, diff.LocalValue ?? Strings.Common_EmptyParen, diff.RemoteValue ?? Strings.Common_UnavailableParen));
            var diffList = diffLines.ToList();
            OpenConfirmActionModal(
                Strings.Mod_RestoreBeforeDeleteTitle,
                Strings.Format(Strings.Mod_RestoreBeforeDeleteBodyFormat, review.Title),
                diffList.Concat([Strings.Mod_RestoreBeforeDeleteTip]),
                Strings.Mod_RestoreGoogleVersionButton,
                isDanger: true,
                async () =>
                {
                    var next = await _googleSync.AcceptRemoteVersionForDeletionAsync(review.OperationId, review.ConfirmationFingerprint);
                    await PresentGoogleRecordDeletionReviewAsync(next);
                },
                copyDiffText: diffList.Count > 0 ? string.Join(Environment.NewLine, diffList) : null);
            return;
        }

        if (review.NeedsFinalConfirmation)
        {
            OpenConfirmActionModal(
                Strings.Mod_DeleteOnGoogleTitle,
                Strings.Format(Strings.Mod_DeleteOnGoogleBodyFormat, review.Title),
                [
                    Strings.Mod_DeleteOnGoogleBullet1,
                    Strings.Mod_DeleteOnGoogleBullet2,
                    Strings.Mod_DeleteOnGoogleBullet3
                ],
                Strings.Mod_DeletePermanentlyButton,
                isDanger: true,
                async () =>
                {
                    var next = await _googleSync.ConfirmRecordDeletionAsync(review.OperationId, review.ConfirmationFingerprint);
                    await PresentGoogleRecordDeletionReviewAsync(next);
                });
        }
    }

    [RelayCommand]
    public Task ResumeGoogleRecordDeletionAsync(SyncAuditEntry? entry)
    {
        var target = entry ?? SelectedSyncAuditEntry;
        if (target?.DeletionOperationId is not Guid operationId)
            return Task.CompletedTask;
        return _actionGate.TryRunAsync($"deletion:resume:{operationId:N}", async () =>
        {
            var review = await _googleSync.RefreshRecordDeletionAsync(operationId);
            await PresentGoogleRecordDeletionReviewAsync(review);
        });
    }

    [RelayCommand]
    public void CopySelectedGoogleDeletionLocalData()
    {
        if (SelectedSyncAuditEntry is not { IsRecordDeletion: true } entry)
            return;
        var changedFields = entry.FieldDiffs.Where(diff => diff.IsChangedLocal).ToList();
        if (changedFields.Count == 0)
        {
            StatusMessage = Strings.Mod_NoLocalDiffsToCopy;
            return;
        }

        var text = string.Join(Environment.NewLine, changedFields.Select(diff => $"{diff.FieldName}: {diff.LocalValue}"));
        try
        {
            Clipboard.SetText(text);
            StatusMessage = Strings.Mod_LocalDiffsCopied;
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("Clipboard", "CopyLocalDeletionDiffs", ex);
            StatusMessage = Strings.Error_CopyClipboardFailed;
        }
    }

    [RelayCommand]
    public void RequestCancelGoogleRecordDeletion(SyncAuditEntry? entry)
    {
        var target = entry ?? SelectedSyncAuditEntry;
        if (target?.DeletionOperationId is not Guid operationId)
            return;
        OpenConfirmActionModal(
            Strings.Mod_CancelDeletionTitle,
            Strings.Format(Strings.Mod_CancelDeletionBodyFormat, target.Title),
            [Strings.Mod_CancelDeletionTip],
            Strings.Mod_CancelDeletionButton,
            isDanger: true,
            async () =>
            {
                try
                {
                    await _googleSync.CancelRecordDeletionAsync(operationId);
                    await LoadSyncAuditAsync();
                    StatusMessage = Strings.Mod_DeletionCancelledPreserved;
                }
                catch (InvalidOperationException ex)
                {
                    AppDiagnosticLog.Default.RecordException("GoogleDeletions", "CancelRecordDeletionAsync", ex, operationId.ToString("N"));
                    StatusMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_UnexpectedOperation, Strings.Error_Cancelled);
                }
            });
    }

    [RelayCommand]
    public async Task SyncGoogleNowAsync()
    {
        if (IsSyncingGoogle)
        {
            return;
        }

        try
        {
            IsSyncingGoogle = true;
            var currentOwner = ActiveOwnerContext;
            if (currentOwner.Kind == OwnerContextKind.Local)
            {
                StatusMessage = Strings.Mod_LocalContextDoesNotPushGoogle;
                return;
            }
            var preCheck = await BuildActiveAuditOverviewAsync();
            if (!preCheck.HasConnectedAccounts)
            {
                StatusMessage = Strings.Mod_NoGoogleAccountConnected;
                return;
            }

            if (preCheck.IsSyncBlocked)
            {
                await RefreshSyncAuditIndicatorsAsync(preCheck);
                var conflictTitles = preCheck.Entries
                    .Where(e => e.IsConflict)
                    .Take(4)
                    .Select(e => $"{e.DomainLabel}: {e.Title} ({e.Subtitle})")
                    .ToList();
                conflictTitles.Add(Strings.Mod_LocalEditsSafeTip);

                StatusMessage = preCheck.BlockReason;
                OpenConfirmActionModal(
                    Strings.Mod_SyncBlockedConflictsTitle,
                    Strings.Format(Strings.Mod_SyncBlockedConflictsBodyFormat, preCheck.TotalConflicts),
                    conflictTitles,
                    Strings.Mod_ResolveInAuditButton,
                    isDanger: false,
                    async () =>
                    {
                        SyncAuditStateFilter = "Conflicts";
                        await NavigateAsync(AppSection.SyncAudit);
                    });
                return;
            }

            var reports = currentOwner.Kind == OwnerContextKind.Account && currentOwner.AccountId.HasValue
                ? new[] { await _googleSync.SyncSingleAccountAsync(currentOwner.AccountId.Value) }
                : await _googleSync.SyncAllAccountsAsync();
            await RefreshCurrentSectionAsync();
            var postOverview = await BuildActiveAuditOverviewAsync();
            await RefreshSyncAuditIndicatorsAsync(postOverview);

            var totalConflicts = Math.Max(reports.Sum(r => r.ConflictsFlagged), postOverview.TotalConflicts);
            if (reports.Any(r => r.BlockedByConflicts) || totalConflicts > 0)
            {
                var conflictDetails = postOverview.Entries
                    .Where(e => e.IsConflict)
                    .Take(4)
                    .Select(e => $"{e.DomainLabel}: {e.Title} — {e.Subtitle}")
                    .ToList();
                conflictDetails.Add(Strings.Mod_PushBlockedTip);

                StatusMessage = Strings.Format(Strings.Mod_SyncBlockedCloudConflictsFormat, totalConflicts);
                OpenConfirmActionModal(
                    Strings.Mod_CloudConflictDetectedTitle,
                    Strings.Format(Strings.Mod_CloudConflictDetectedBodyFormat, totalConflicts),
                    conflictDetails,
                    Strings.Mod_OpenConflictAuditButton,
                    isDanger: false,
                    async () =>
                    {
                        SyncAuditStateFilter = "Conflicts";
                        await NavigateAsync(AppSection.SyncAudit);
                    });
                return;
            }

            var firstErr = reports.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.ErrorMessage));
            if (firstErr is not null)
            {
                StatusMessage = Strings.Format(Strings.Mod_AccountSyncErrorFormat, firstErr.Email, firstErr.ErrorMessage ?? Strings.Error_SyncFailedGeneric);
                return;
            }

            var pushedTotal = reports.Sum(r => r.OutboxProcessed);
            var pulledTotal = reports.Sum(r => r.ContactsPulled + r.EventsPulled + r.TasksPulled);
            StatusMessage = Strings.Format(Strings.Mod_SyncAllCompletedFormat, pushedTotal, pulledTotal, reports.Count);
        }
        finally
        {
            IsSyncingGoogle = false;
        }
    }

    // --- Finance ---

    public void UpdatePurchasePreview(
        long totalCents,
        DateOnly purchaseDate,
        Guid accountId,
        PurchaseModality modality,
        int installments)
    {
        var acc = PaymentAccounts.FirstOrDefault(a => a.Id == accountId);
        if (acc is null || totalCents <= 0)
        {
            PurchasePreviewText = string.Empty;
            return;
        }

        var dummy = new Purchase
        {
            Description = Strings.Common_Preview,
            TotalAmountCents = totalCents,
            PurchaseDate = purchaseDate,
            PaymentAccountId = accountId,
            Modality = modality,
            InstallmentCount = Math.Max(1, installments)
        };
        var obs = BillingCycleCalculator.BuildObligationsForPurchase(dummy, acc);
        if (obs.Count == 0)
        {
            PurchasePreviewText = string.Empty;
            return;
        }

        var first = obs[0];
        var last = obs[^1];
        PurchasePreviewText = modality == PurchaseModality.Installments
            ? Strings.Format(Strings.Mod_FirstInstallmentFormat, DomainPrimitives.FormatBrl(first.AmountCents), first.DueDate, DomainPrimitives.FormatBrl(last.AmountCents), last.DueDate)
            : Strings.Format(Strings.Mod_FirstChargeFormat, DomainPrimitives.FormatBrl(first.AmountCents), first.DueDate);
    }

    public async Task AddPaymentAccountAsync(
        string name,
        PaymentAccountKind kind,
        int dueDay,
        ClosingRuleKind closingRule,
        int closingValue,
        ClosingDayPurchaseRule closingDayBehavior)
    {
        if (string.IsNullOrWhiteSpace(name))
            return;
        var acc = new PaymentAccount
        {
            OwnerAccountId = await ResolveNewRecordOwnerAsync(),
            Name = name.Trim(),
            Kind = kind,
            DueDayOfMonth = Math.Clamp(dueDay, 1, 31),
            ClosingRuleKind = closingRule,
            ClosingDayOrOffset = Math.Clamp(closingValue, 1, 31),
            ClosingDayBehavior = closingDayBehavior
        };

        using var db = _vaultSession.CreateDbContext();
        db.PaymentAccounts.Add(acc);
        await db.SaveChangesAsync();

        var cycles = BillingCycleCalculator.PreviewNextCycles(acc, DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime), 3);
        CyclePreviewText = Strings.Modal_NextCyclesPrefix + string.Join(" | ", cycles.Select(c => Strings.Format(Strings.Modal_CycleCloseDueFormat, c.ClosingDate, c.DueDate)));

        await LoadFinanceAsync();
        StatusMessage = Strings.Format(Strings.Mod_AccountCreatedFormat, acc.Name);
    }

    public async Task AddPurchaseAsync(
        string description,
        long totalCents,
        DateOnly purchaseDate,
        string? vendorName,
        Guid accountId,
        PurchaseModality modality,
        int installments = 1,
        DateOnly? explicitDueDate = null)
    {
        if (string.IsNullOrWhiteSpace(description) || totalCents <= 0)
            return;
        await _financeService.CreatePurchaseAsync(
            description, totalCents, purchaseDate, vendorName, accountId, modality, installments,
            explicitSingleDueDate: explicitDueDate);
        await LoadFinanceAsync();
        StatusMessage = Strings.Mod_PurchaseRecorded;
    }

    public async Task SetInitialBalanceAsync(long amountCents, DateOnly asOfDate)
    {
        using var db = _vaultSession.CreateDbContext();
        db.BalanceSnapshots.Add(new BalanceSnapshot
        {
            OwnerAccountId = await ResolveNewRecordOwnerAsync(),
            AsOfDate = asOfDate,
            AmountCents = amountCents,
            CreatedAtUtc = _timeProvider.GetUtcNow()
        });
        await db.SaveChangesAsync();
        await LoadFinanceAsync();
        StatusMessage = Strings.Mod_OpeningBalanceRecorded;
    }

    public async Task AddExpectedIncomeAsync(string description, long amountCents, DateOnly expectedDate)
    {
        if (string.IsNullOrWhiteSpace(description) || amountCents <= 0)
            return;
        using var db = _vaultSession.CreateDbContext();
        db.ExpectedIncomes.Add(new ExpectedIncome
        {
            OwnerAccountId = await ResolveNewRecordOwnerAsync(),
            Description = description.Trim(),
            AmountCents = amountCents,
            ExpectedDate = expectedDate
        });
        await db.SaveChangesAsync();
        await LoadFinanceAsync();
        StatusMessage = Strings.Mod_ExpectedIncomeSaved;
    }

    [RelayCommand]
    public Task SettleObligationFullAsync(Guid obligationId) =>
        _actionGate.TryRunAsync($"finance:settle:{obligationId:N}", async () =>
        {
            using var db = _vaultSession.CreateDbContext();
            var ob = await InActiveContext(db.FinancialObligations).AsNoTracking().FirstOrDefaultAsync(o => o.Id == obligationId);
            if (ob is null || ob.RemainingCents <= 0)
                return;

            var res = await _financeService.SettleObligationAsync(
                obligationId, ob.RemainingCents, DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime));
            StatusMessage = res.IsSuccess ? Strings.Mod_SettlementRecorded : res.ErrorMessage;
            await LoadFinanceAsync();
        });

    [RelayCommand]
    public async Task ToggleIncludeExpectedIncomesAsync()
    {
        IncludeExpectedIncomes = !IncludeExpectedIncomes;
        await LoadFinanceAsync();
    }

    // --- Subscriptions & Notes ---

    public async Task AddSubscriptionAsync(
        string serviceName,
        string paidBy,
        bool isPaidBySelf,
        long amountCents,
        DateOnly nextRenewal,
        RecurrenceUnit periodUnit = RecurrenceUnit.Months,
        int periodInterval = 1)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
            return;
        await _subscriptionService.CreateSubscriptionAsync(
            serviceName, paidBy, isPaidBySelf, amountCents, nextRenewal, periodUnit, periodInterval,
            ownerSelection: IsAllOwnerContext ? SelectedCreationOwnerChoice?.Selection : null);
        await LoadSubscriptionsAsync();
        StatusMessage = Strings.Mod_SubscriptionSaved;
    }

    public async Task AddNoteGroupAsync(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return;
        await _notesService.CreateGroupAsync(name, ownerSelection: IsAllOwnerContext ? SelectedCreationOwnerChoice?.Selection : null);
        await LoadNotesAsync();
        StatusMessage = Strings.Mod_GroupCreated;
    }

    public async Task AddNoteAsync(string title, string body, Guid? groupId)
    {
        if (string.IsNullOrWhiteSpace(title))
            return;
        var note = await _notesService.CreateNoteAsync(title, body, groupId,
            ownerSelection: IsAllOwnerContext ? SelectedCreationOwnerChoice?.Selection : null);
        await LoadNotesAsync();
        SelectedNote = NotesList.FirstOrDefault(n => n.Id == note.Id);
        StatusMessage = Strings.Mod_NoteCreated;
    }

    [RelayCommand]
    public Task SaveSelectedNoteAsync()
    {
        if (SelectedNote is null)
            return Task.CompletedTask;
        var note = SelectedNote;
        var id = note.Id;
        return _actionGate.TryRunAsync($"note:save:{id:N}", async () =>
        {
            try
            {
                await _notesService.UpdateNoteAsync(id, note.Title, note.Body, note.UpdatedAtUtc);
            }
            catch (InvalidOperationException ex)
            {
                AppDiagnosticLog.Default.RecordException("Notes", "SaveSelectedNoteAsync", ex, id.ToString("N"));
                StatusMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_UnexpectedOperation, Strings.Error_Cancelled);
                return;
            }
            _selectedNoteBaseline = string.Empty;
            await LoadNotesAsync();
            SelectedNote = NotesList.FirstOrDefault(n => n.Id == id);
            ResetInlineDirtyBaselines();
            StatusMessage = Strings.Mod_NoteAutoSaved;
        });
    }

    [RelayCommand]
    public Task MoveNoteUpAsync(Guid noteId) =>
        _actionGate.TryRunAsync($"note:move:{noteId:N}", async () =>
        {
            var idx = -1;
            NoteItem? target = null;
            for (var i = 0; i < NotesList.Count; i++)
            {
                if (NotesList[i].Id == noteId)
                {
                    idx = i;
                    target = NotesList[i];
                    break;
                }
            }
            if (target is null || idx <= 0)
                return;

            await _notesService.MoveAndReorderNoteAsync(noteId, target.GroupId, idx - 1);
            await LoadNotesAsync();
        });

    [RelayCommand]
    public Task MoveNoteDownAsync(Guid noteId) =>
        _actionGate.TryRunAsync($"note:move:{noteId:N}", async () =>
        {
            var idx = -1;
            NoteItem? target = null;
            for (var i = 0; i < NotesList.Count; i++)
            {
                if (NotesList[i].Id == noteId)
                {
                    idx = i;
                    target = NotesList[i];
                    break;
                }
            }
            if (target is null || idx < 0 || idx >= NotesList.Count - 1)
                return;

            await _notesService.MoveAndReorderNoteAsync(noteId, target.GroupId, idx + 1);
            await LoadNotesAsync();
        });

    public async Task MoveSelectedNoteToGroupAsync(Guid? groupId)
    {
        if (SelectedNote is null)
            return;
        var noteId = SelectedNote.Id;
        await _notesService.MoveAndReorderNoteAsync(noteId, groupId, 0);
        await LoadNotesAsync();
        SelectedNote = NotesList.FirstOrDefault(n => n.Id == noteId);
        IsNoteGroupManagerExpanded = false;
        StatusMessage = groupId.HasValue ? Strings.Mod_NoteMovedToGroup : Strings.Mod_NoteRemovedFromGroup;
    }

    [RelayCommand]
    public void RequestMoveSelectedNoteToGroup()
    {
        if (SelectedNote is null)
            return;
        if (SelectedNoteEditorGroup is null)
        {
            StatusMessage = Strings.Mod_SelectGroupBeforeMoving;
            return;
        }

        var targetGroup = SelectedNoteEditorGroup;
        var noteTitle = SelectedNote.Title;
        OpenConfirmActionModal(
            Strings.Mod_ChangeNoteGroupTitle,
            Strings.Format(Strings.Mod_ChangeNoteGroupBodyFormat, noteTitle, targetGroup.Name),
            [
                Strings.Format(Strings.Mod_ChangeNoteGroupBullet1Format, targetGroup.Name),
                Strings.Mod_ChangeNoteGroupBullet2
            ],
            Strings.Mod_ConfirmChangeButton,
            isDanger: false,
            () => MoveSelectedNoteToGroupAsync(targetGroup.Id));
    }

    [RelayCommand]
    public void RequestClearSelectedNoteGroup()
    {
        if (SelectedNote is null || !SelectedNote.GroupId.HasValue)
            return;
        var noteTitle = SelectedNote.Title;
        OpenConfirmActionModal(
            Strings.Mod_RemoveNoteFromGroupTitle,
            Strings.Format(Strings.Mod_RemoveNoteFromGroupBodyFormat, noteTitle),
            [
                Strings.Mod_RemoveNoteFromGroupBullet1,
                Strings.Mod_RemoveNoteFromGroupBullet2
            ],
            Strings.Mod_RemoveFromGroupButton,
            isDanger: false,
            () => MoveSelectedNoteToGroupAsync(null));
    }

    [RelayCommand]
    public void RequestDeleteNote(NoteItem? note)
    {
        var target = note ?? SelectedNote;
        if (target is null)
            return;
        OpenConfirmActionModal(
            Strings.Mod_DeleteNoteTitle,
            Strings.Format(Strings.Mod_DeleteNoteBodyFormat, target.Title),
            [
                Strings.Mod_DeleteNoteBullet1,
                Strings.Mod_OperationIrreversible
            ],
            Strings.Mod_DeleteNoteTitle,
            isDanger: true,
            () => DeleteNoteAsync(target.Id));
    }

    public async Task DeleteNoteAsync(Guid noteId)
    {
        var res = await _notesService.DeleteNoteAsync(noteId);
        if (!res.IsSuccess)
        {
            StatusMessage = res.ErrorMessage;
            return;
        }
        if (SelectedNote?.Id == noteId)
            SelectedNote = null;
        await LoadNotesAsync();
        StatusMessage = Strings.Mod_NoteDeleted;
    }

    [RelayCommand]
    public async Task RequestDeleteSelectedNoteGroupAsync()
    {
        if (!SelectedNoteGroupFilterId.HasValue)
        {
            StatusMessage = Strings.Mod_SelectSpecificGroupToDelete;
            return;
        }

        var group = NoteGroups.FirstOrDefault(g => g.Id == SelectedNoteGroupFilterId.Value);
        if (group is null)
            return;

        using var db = _vaultSession.CreateDbContext();
        var noteCount = await InActiveContext(db.Notes).CountAsync(n => n.GroupId == group.Id && n.OwnerAccountId == group.OwnerAccountId);
        if (noteCount > 0)
        {
            OpenNoticeModal(
                Strings.Mod_GroupCannotBeDeletedTitle,
                Strings.Format(Strings.Mod_GroupCannotBeDeletedBodyFormat, group.Name, noteCount),
                [
                    Strings.Mod_GroupCannotBeDeletedBullet1,
                    Strings.Mod_GroupCannotBeDeletedBullet2
                ]);
            StatusMessage = Strings.Format(Strings.Mod_GroupHasNotesStatusFormat, group.Name, noteCount);
            return;
        }

        OpenConfirmActionModal(
            Strings.Mod_DeleteGroupTitle,
            Strings.Format(Strings.Mod_DeleteGroupBodyFormat, group.Name),
            [
                Strings.Mod_DeleteGroupBullet
            ],
            Strings.Mod_DeleteGroupButton,
            isDanger: true,
            () => DeleteNoteGroupAsync(group.Id));
    }

    public async Task DeleteNoteGroupAsync(Guid groupId)
    {
        var res = await _notesService.DeleteGroupAsync(groupId);
        if (!res.IsSuccess)
        {
            StatusMessage = res.ErrorMessage;
            return;
        }

        if (SelectedNoteGroupFilterId == groupId)
        {
            SelectedNoteGroupFilterId = null;
        }
        await LoadNotesAsync();
        StatusMessage = Strings.Mod_GroupDeleted;
    }

    [RelayCommand]
    public void RequestDeleteObligation(FinancialObligation? ob)
    {
        if (ob is null)
            return;
        OpenConfirmActionModal(
            Strings.Mod_DeleteObligationTitle,
            Strings.Format(Strings.Mod_DeleteObligationBodyFormat, ob.Description, DomainPrimitives.FormatBrl(ob.AmountCents)),
            [
                Strings.Mod_DeleteObligationBullet1,
                Strings.Mod_DeleteObligationBullet2,
                Strings.Mod_DeleteObligationBullet3
            ],
            Strings.Mod_DeleteObligationButton,
            isDanger: true,
            () => DeleteObligationAsync(ob.Id));
    }

    public async Task DeleteObligationAsync(Guid obligationId)
    {
        var res = await _financeService.DeleteObligationAsync(obligationId);
        StatusMessage = res.IsSuccess ? Strings.Mod_ObligationDeleted : res.ErrorMessage;
        await LoadFinanceAsync();
        await RefreshDashboardIndicatorsAsync();
    }

    [RelayCommand]
    public void RequestDeletePaymentAccount(PaymentAccount? acc)
    {
        if (acc is null)
            return;
        OpenConfirmActionModal(
            Strings.Mod_DeletePaymentAccountTitle,
            Strings.Format(Strings.Mod_DeletePaymentAccountBodyFormat, acc.Name),
            [
                Strings.Mod_DeletePaymentAccountBullet
            ],
            Strings.Mod_DeletePaymentAccountButton,
            isDanger: true,
            () => DeletePaymentAccountAsync(acc.Id));
    }

    public async Task DeletePaymentAccountAsync(Guid accountId)
    {
        var res = await _financeService.DeletePaymentAccountAsync(accountId);
        StatusMessage = res.IsSuccess ? Strings.Mod_PaymentAccountDeleted : res.ErrorMessage;
        await LoadFinanceAsync();
    }

    [RelayCommand]
    public void RequestDeleteSubscription(SubscriptionItem? sub)
    {
        if (sub is null)
            return;
        OpenConfirmActionModal(
            Strings.Mod_DeleteSubTitle,
            Strings.Format(Strings.Mod_DeleteSubBodyFormat, sub.ServiceName),
            [
                Strings.Mod_DeleteSubBullet
            ],
            Strings.Mod_DeleteSubTitle,
            isDanger: true,
            () => DeleteSubscriptionAsync(sub.Id));
    }

    public async Task DeleteSubscriptionAsync(Guid subscriptionId)
    {
        var res = await _subscriptionService.DeleteSubscriptionAsync(subscriptionId);
        if (SelectedSubscription?.Id == subscriptionId)
            SelectedSubscription = null;
        StatusMessage = res.IsSuccess ? Strings.Mod_SubDeleted : res.ErrorMessage;
        await LoadSubscriptionsAsync();
        await RefreshDashboardIndicatorsAsync();
    }

    // --- Alerts & Settings ---

    [RelayCommand]
    public async Task OpenTodayItemAsync(TodayAttentionItem? item)
    {
        if (item is null)
            return;
        await OpenAlertOriginAsync(new AlertItem
        {
            SourceKind = item.SourceKind,
            SourceEntityId = item.SourceEntityId,
            SecondaryAccountId = item.SecondaryAccountId,
            OccurrenceDate = item.Date
        });
    }

    [RelayCommand]
    public async Task OpenTodayBirthdayAsync(TodayBirthdayCard? card)
    {
        if (card is null)
            return;
        await NavigateAsync(AppSection.People);
        SelectedPerson = PeopleList.FirstOrDefault(p => p.Id == card.PersonId);
    }

    [RelayCommand]
    public async Task OpenTodayBirthdaysShortcutAsync()
    {
        var first = TodayBirthdays.FirstOrDefault();
        await NavigateAsync(AppSection.People);
        if (first is not null && TodayBirthdays.Count == 1)
        {
            SelectedPerson = PeopleList.FirstOrDefault(p => p.Id == first.PersonId);
        }
    }

    [RelayCommand]
    public async Task RemoveAlertAsync(Guid alertId)
    {
        var res = await _alertEngine.RemoveAlertAsync(alertId, Strings.Modal_AlertRemovedDefaultReason);
        StatusMessage = res.IsSuccess ? Strings.Mod_PendingAlertRemoved : res.ErrorMessage;
        await LoadAlertsAsync();
    }

    [RelayCommand]
    public async Task UnmutePersonAsync(Guid personId)
    {
        await _alertEngine.MutePersonBirthdaysAsync(personId, false);
        await LoadSettingsAsync();
        StatusMessage = Strings.Mod_BirthdaysReenabled;
    }

    public void StageGoogleOAuthDraft(string? clientId, string? clientSecret, bool fromJson = false)
    {
        _pendingGoogleOAuthClientId = string.IsNullOrWhiteSpace(clientId) ? null : clientId.Trim();
        _pendingGoogleOAuthClientSecret = string.IsNullOrWhiteSpace(clientSecret) ? null : clientSecret.Trim();
        HasPendingGoogleOAuthDraft = _pendingGoogleOAuthClientId is not null || _pendingGoogleOAuthClientSecret is not null;
        IsGoogleOAuthDraftFromJson = fromJson && HasPendingGoogleOAuthDraft;
        RefreshGoogleOAuthStatus();
    }

    [RelayCommand]
    public void DiscardPendingGoogleOAuthDraft()
    {
        var hadDraft = HasPendingGoogleOAuthDraft || _pendingGoogleOAuthClientId is not null || _pendingGoogleOAuthClientSecret is not null;
        _pendingGoogleOAuthClientId = null;
        _pendingGoogleOAuthClientSecret = null;
        HasPendingGoogleOAuthDraft = false;
        IsGoogleOAuthDraftFromJson = false;
        RefreshGoogleOAuthStatus();
        if (hadDraft)
        {
            GoogleOAuthDraftCleared?.Invoke(this, EventArgs.Empty);
        }
    }

    public void RequestDiscardOAuthDraftOnClose(Action continueCloseAction)
    {
        OpenConfirmActionModal(
            Strings.VM_DiscardOAuthDraftTitle,
            Strings.Mod_DiscardOAuthBody,
            [
                Strings.VM_DiscardOAuthDraftBullet1,
                Strings.VM_DiscardOAuthDraftBullet2Nav
            ],
            Strings.VM_DiscardAndLeave,
            isDanger: true,
            () =>
            {
                DiscardPendingGoogleOAuthDraft();
                continueCloseAction();
                return Task.CompletedTask;
            });
    }

    [RelayCommand]
    public void RequestRemoveGoogleOAuthCredential()
    {
        if (ConnectedAccounts.Count > 0)
        {
            OpenNoticeModal(
                Strings.Mod_ConnectedAccountsExistTitle,
                Strings.Mod_ConnectedAccountsExistBody,
                [
                    Strings.Mod_ConnectedAccountsExistBullet1,
                    Strings.Mod_ConnectedAccountsExistBullet2
                ]);
            return;
        }
        if (!HasSavedGoogleOAuthCredentials)
            return;

        var bullets = new List<string>
        {
            Strings.Mod_RemoveOAuthBullet1
        };
        bullets.Add(Strings.Mod_RemoveOAuthBullet2);

        OpenConfirmActionModal(
            Strings.Mod_RemoveOAuthTitle,
            Strings.Mod_RemoveOAuthBody,
            bullets,
            Strings.Mod_RemoveOAuthButton,
            isDanger: true,
            RemoveGoogleOAuthCredentialAsync);
    }

    public async Task RemoveGoogleOAuthCredentialAsync()
    {
        await _googleSync.RemoveOAuthCredentialsAsync();
        DiscardPendingGoogleOAuthDraft();
        await LoadSettingsAsync();
        await RefreshSyncAuditIndicatorsAsync();
        StatusMessage = Strings.Mod_OAuthRemovedStatus;
    }

    public async Task ImportGoogleOAuthJsonAsync(string filePath)
    {
        var json = await System.IO.File.ReadAllTextAsync(filePath);
        if (!_googleSync.TryParseClientSecretsJson(AccountProviderKind.Google, json, out var clientId, out var clientSecret))
        {
            StatusMessage = Strings.Mod_InvalidOAuthJson;
            return;
        }

        GoogleOAuthDraftCleared?.Invoke(this, EventArgs.Empty);
        StageGoogleOAuthDraft(clientId, clientSecret, fromJson: true);
        StatusMessage = Strings.Mod_OAuthJsonLoadedStatus;
    }

    [RelayCommand]
    public Task ConnectGoogleAccountAsync()
    {
        if (!ConnectGoogleScopeContacts && !ConnectGoogleScopeCalendar && !ConnectGoogleScopeTasks)
        {
            StatusMessage = Strings.Mod_SelectOneServiceBeforeConnect;
            return Task.CompletedTask;
        }

        if (HasPendingGoogleOAuthDraft && string.IsNullOrWhiteSpace(_pendingGoogleOAuthClientId))
        {
            IsGoogleOAuthPanelExpanded = true;
            StatusMessage = HasSavedGoogleOAuthCredentials
                ? Strings.Mod_ClientIdRequiredToReplace
                : Strings.Mod_ClientIdRequiredBeforeConnect;
            return Task.CompletedTask;
        }

        return _actionGate.TryRunAsync("google:connect", async () =>
        {
            var pendingCredentials = !string.IsNullOrWhiteSpace(_pendingGoogleOAuthClientId)
                ? new GoogleOAuthClientCredentials(_pendingGoogleOAuthClientId, _pendingGoogleOAuthClientSecret)
                : null;

            try
            {
                var res = await _googleSync.ConnectAccountAsync(
                    new AccountConnectionRequest(
                        AccountProviderKind.Google,
                        ConnectGoogleScopeContacts,
                        ConnectGoogleScopeCalendar,
                        ConnectGoogleScopeTasks,
                        ConnectGoogleEnableMeridianDataBackup,
                        PendingCredentials: pendingCredentials,
                        OAuthProfileId: pendingCredentials is null ? SelectedOAuthProfile?.Id : null));

                if (!res.IsSuccess)
                {
                    if (!IsGoogleOAuthConfigured && !HasPendingGoogleOAuthDraft)
                    {
                        IsGoogleOAuthPanelExpanded = true;
                    }
                    StatusMessage = res.ErrorMessage;
                    return;
                }

                var savedNewCred = pendingCredentials is not null;
                DiscardPendingGoogleOAuthDraft();
                IsGoogleOAuthPanelExpanded = false;
                await LoadSettingsAsync();
                if (savedNewCred)
                {
                    HasSavedGoogleOAuthCredentials = true;
                    RefreshGoogleOAuthStatus();
                }
                await RefreshSyncAuditIndicatorsAsync();
                StatusMessage = savedNewCred
                    ? Strings.Format(Strings.Mod_GoogleAccountConnectedSaved, res.Value!.Email)
                    : Strings.Format(Strings.Mod_GoogleAccountConnected, res.Value!.Email);
            }
            catch (Exception ex)
            {
                AppDiagnosticLog.Default.RecordException("GoogleOAuth", "ConnectGoogleAsync", ex);
                if (!IsGoogleOAuthConfigured && !HasPendingGoogleOAuthDraft)
                {
                    IsGoogleOAuthPanelExpanded = true;
                }
                StatusMessage = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_SyncFailedGeneric, Strings.Error_Cancelled, Strings.Error_Unauthorized, Strings.Error_Forbidden);
            }
        });
    }

    [RelayCommand]
    public async Task ToggleAccountContactsSyncAsync(ConnectedAccount? account)
    {
        if (account is null)
            return;
        var enabled = !account.EnableContactsSync;
        if (!enabled)
        {
            RequestDisableGoogleService(account, "Contatos", () => SetAccountSyncServiceAsync(account, SyncAuditDomainKind.Contact, enabled: false));
            return;
        }
        await SetAccountSyncServiceAsync(account, SyncAuditDomainKind.Contact, enabled: true);
    }

    [RelayCommand]
    public async Task ToggleAccountCalendarSyncAsync(ConnectedAccount? account)
    {
        if (account is null)
            return;
        var enabled = !account.EnableCalendarSync;
        if (!enabled)
        {
            RequestDisableGoogleService(account, "Agenda", () => SetAccountSyncServiceAsync(account, SyncAuditDomainKind.Event, enabled: false));
            return;
        }
        await SetAccountSyncServiceAsync(account, SyncAuditDomainKind.Event, enabled: true);
    }

    [RelayCommand]
    public async Task ToggleAccountTasksSyncAsync(ConnectedAccount? account)
    {
        if (account is null)
            return;
        var enabled = !account.EnableTasksSync;
        if (!enabled)
        {
            RequestDisableGoogleService(account, "Tarefas", () => SetAccountSyncServiceAsync(account, SyncAuditDomainKind.Task, enabled: false));
            return;
        }
        await SetAccountSyncServiceAsync(account, SyncAuditDomainKind.Task, enabled: true);
    }

    private void RequestDisableGoogleService(ConnectedAccount account, string service, Func<Task> onConfirm) =>
        OpenConfirmActionModal(
            Strings.Format(Strings.Mod_DisableServiceTitleFormat, service),
            Strings.Format(Strings.Mod_DisableServiceBodyFormat, service, account.Email),
            [
                Strings.Mod_DisableServiceBullet1,
                Strings.Mod_DisableServiceBullet2,
                Strings.Mod_DisableServiceBullet3
            ],
            Strings.Format(Strings.Mod_DisableServiceTitleFormat, service),
            isDanger: true,
            onConfirm);

    private async Task SetAccountSyncServiceAsync(ConnectedAccount account, SyncAuditDomainKind domain, bool enabled)
    {
        await using var accountOperation = await _accountOperationCoordinator.AcquireAsync([account.Id]);
        using (var db = _vaultSession.CreateDbContext())
        {
            var target = await db.ConnectedAccounts.FirstOrDefaultAsync(item => item.Id == account.Id);
            if (target is null)
                return;
            switch (domain)
            {
                case SyncAuditDomainKind.Contact:
                    target.EnableContactsSync = enabled;
                    break;
                case SyncAuditDomainKind.Event:
                    target.EnableCalendarSync = enabled;
                    break;
                case SyncAuditDomainKind.Task:
                    target.EnableTasksSync = enabled;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(domain));
            }
            await db.SaveChangesAsync();
        }

        await LoadSettingsAsync();
        await RefreshSyncAuditIndicatorsAsync();
        var updated = ConnectedAccounts.FirstOrDefault(item => item.Id == account.Id) ?? account;
        var (service, scope) = domain switch
        {
            SyncAuditDomainKind.Contact => ("Contatos", "contacts"),
            SyncAuditDomainKind.Event => ("Agenda", "calendar"),
            SyncAuditDomainKind.Task => ("Tarefas", "tasks"),
            _ => throw new ArgumentOutOfRangeException(nameof(domain))
        };
        var needsReauth = enabled && !string.IsNullOrWhiteSpace(updated.GrantedScopes) &&
                          !updated.GrantedScopes.Contains(scope, StringComparison.OrdinalIgnoreCase);
        StatusMessage = needsReauth
            ? Strings.Format(Strings.Mod_ServiceMarkedNeedsAuthFormat, service, updated.Email)
            : enabled
                ? Strings.Format(Strings.Mod_ServiceEnabledForFormat, service, updated.Email)
                : Strings.Format(Strings.Mod_ServiceDisabledForFormat, service, updated.Email);
    }

    [RelayCommand]
    public async Task GoToPendingMetaReviewAsync()
    {
        await NavigateAsync(AppSection.People);
    }

    // --- Sincronização e Auditoria (3-Way Base vs Local vs Google Cloud) ---

    public async Task RefreshSyncAuditIndicatorsAsync(SyncAuditOverview? precomputed = null)
    {
        if (IsLocked || !_vaultSession.IsVaultOpened)
            return;
        var overview = precomputed ?? await BuildActiveAuditOverviewAsync();
        ApplyOverviewCounters(overview);
        if (CurrentSection == AppSection.SyncAudit)
        {
            PopulateSyncAuditCollections(overview);
        }
    }

    public async Task LoadSyncAuditAsync()
    {
        if (IsLocked || !_vaultSession.IsVaultOpened)
            return;
        ShowChangeHistoryTab = false;
        ShowTransferOperationsTab = false;
        var overview = await BuildActiveAuditOverviewAsync();
        ApplyOverviewCounters(overview);
        PopulateSyncAuditCollections(overview);
    }

    private Task<SyncAuditOverview> BuildActiveAuditOverviewAsync() => ActiveOwnerContext.Kind switch
    {
        OwnerContextKind.Local => Task.FromResult(new SyncAuditOverview(0, 0, 0, false, false, null, Strings.Mod_LocalContextSyncDisabled, [], [])),
        OwnerContextKind.Account when ActiveOwnerContext.AccountId.HasValue => _googleSync.BuildAuditOverviewAsync(ActiveOwnerContext.AccountId.Value),
        _ => _googleSync.BuildAuditOverviewAsync()
    };

    private void ApplyOverviewCounters(SyncAuditOverview overview)
    {
        SyncAuditReadyCount = overview.TotalReadyToPush;
        SyncAuditConflictCount = overview.TotalConflicts;
        SyncAuditSyncedCount = overview.TotalSynced;
        HasSyncConflicts = overview.IsSyncBlocked;
        HasGoogleAccountsConnected = overview.HasConnectedAccounts;
        SyncBlockReason = overview.BlockReason;
        SyncLastGlobalSummary = overview.LastGlobalSyncSummary;

        SyncAuditBadge = overview.TotalConflicts > 0
            ? $"! {overview.TotalConflicts}"
            : overview.TotalReadyToPush > 0
                ? overview.TotalReadyToPush.ToString(CultureInfo.InvariantCulture)
                : string.Empty;

        UpdateDomainBadgesFromEntries(overview.Entries);
    }

    private void UpdateDomainBadgesFromEntries(IReadOnlyList<SyncAuditEntry> entries)
    {
        static string FormatDomainBadge(IEnumerable<SyncAuditEntry> items)
        {
            var list = items.ToList();
            var conflicts = list.Count(e => e.IsConflict);
            if (conflicts > 0)
                return $"! {conflicts}";
            var ready = list.Count(e => e.IsReadyToPush);
            return ready > 0 ? ready.ToString(CultureInfo.InvariantCulture) : string.Empty;
        }

        SyncAuditContactsBadgeCount = FormatDomainBadge(entries.Where(e => e.Domain == SyncAuditDomainKind.Contact));
        SyncAuditEventsBadgeCount = FormatDomainBadge(entries.Where(e => e.Domain == SyncAuditDomainKind.Event));
        SyncAuditTasksBadgeCount = FormatDomainBadge(entries.Where(e => e.Domain == SyncAuditDomainKind.Task));
        UpdateActiveDomainCounters(entries);
    }

    private void UpdateActiveDomainCounters(IEnumerable<SyncAuditEntry>? source = null)
    {
        var entries = (source ?? SyncAuditEntries).ToList();
        IEnumerable<SyncAuditEntry> scoped = SyncAuditDomainFilter switch
        {
            "Contact" => entries.Where(e => e.Domain == SyncAuditDomainKind.Contact),
            "Event" => entries.Where(e => e.Domain == SyncAuditDomainKind.Event),
            "Task" => entries.Where(e => e.Domain == SyncAuditDomainKind.Task),
            _ => entries
        };

        var list = scoped.ToList();
        ActiveDomainConflictCount = list.Count(e => e.IsConflict);
        ActiveDomainReadyCount = list.Count(e => e.IsReadyToPush);
        ActiveDomainActionableCount = ActiveDomainConflictCount + ActiveDomainReadyCount;
        ActiveDomainSyncedCount = list.Count(e => e.State == SyncAuditItemState.Synced);
        ActiveDomainAllCount = list.Count;
        ActiveDomainHasConflicts = ActiveDomainConflictCount > 0;

        var domainTitle = SyncAuditDomainFilter switch
        {
            "Event" => Strings.Schedule_TabCalendar,
            "Task" => Strings.Schedule_TabTasks,
            _ => Strings.Nav_Contacts
        };
        ActiveDomainSyncButtonLabel = ActiveDomainConflictCount > 0
            ? Strings.Format(Strings.Mod_SyncDomainConflictsFormat, domainTitle, ActiveDomainConflictCount)
            : ActiveDomainReadyCount > 0
                ? Strings.Format(Strings.Mod_SyncDomainCountFormat, domainTitle, ActiveDomainReadyCount)
                : Strings.Format(Strings.Mod_SyncDomainFormat, domainTitle);
    }

    private void PopulateSyncAuditCollections(SyncAuditOverview overview)
    {
        var prevSelectedId = SelectedSyncAuditEntry?.EntityId;
        var prevSelectedDomain = SelectedSyncAuditEntry?.Domain;

        SyncModuleSummaries.Clear();
        foreach (var row in overview.ModuleRows)
        {
            SyncModuleSummaries.Add(row);
        }

        SyncAuditEntries.Clear();
        foreach (var entry in overview.Entries)
        {
            SyncAuditEntries.Add(entry);
        }

        RebuildFilteredSyncAuditEntries();

        if (prevSelectedId.HasValue && prevSelectedDomain.HasValue)
        {
            SelectedSyncAuditEntry = FilteredSyncAuditEntries.FirstOrDefault(
                e => e.EntityId == prevSelectedId.Value && e.Domain == prevSelectedDomain.Value);
        }

        SelectedSyncAuditEntry ??= FilteredSyncAuditEntries.FirstOrDefault(e => e.IsConflict)
                                   ?? FilteredSyncAuditEntries.FirstOrDefault(e => e.IsReadyToPush);
    }

    private void RebuildFilteredSyncAuditEntries()
    {
        UpdateActiveDomainCounters();

        IEnumerable<SyncAuditEntry> query = SyncAuditEntries;

        query = SyncAuditStateFilter switch
        {
            "Conflicts" => query.Where(e => e.IsConflict),
            "Ready" => query.Where(e => e.IsReadyToPush),
            "Synced" => query.Where(e => e.State == SyncAuditItemState.Synced),
            "All" => query,
            _ => query.Where(e => e.IsConflict || e.IsReadyToPush) // "Actionable"
        };

        query = SyncAuditDomainFilter switch
        {
            "Contact" => query.Where(e => e.Domain == SyncAuditDomainKind.Contact),
            "Event" => query.Where(e => e.Domain == SyncAuditDomainKind.Event),
            "Task" => query.Where(e => e.Domain == SyncAuditDomainKind.Task),
            _ => query
        };

        FilteredSyncAuditEntries.Clear();
        foreach (var item in query)
        {
            FilteredSyncAuditEntries.Add(item);
        }
    }

    [RelayCommand]
    public void SetSyncAuditStateFilter(string mode)
    {
        SyncAuditStateFilter = string.IsNullOrWhiteSpace(mode) ? "Actionable" : mode;
        RebuildFilteredSyncAuditEntries();
        SelectedSyncAuditEntry = FilteredSyncAuditEntries.FirstOrDefault();
    }

    [RelayCommand]
    public void SetSyncAuditDomainFilter(string domain)
    {
        SyncAuditDomainFilter = string.IsNullOrWhiteSpace(domain) ? "Contact" : domain;
        RebuildFilteredSyncAuditEntries();
        SelectedSyncAuditEntry = FilteredSyncAuditEntries.FirstOrDefault(e => e.IsConflict)
                                   ?? FilteredSyncAuditEntries.FirstOrDefault(e => e.IsReadyToPush)
                                   ?? FilteredSyncAuditEntries.FirstOrDefault();
    }

    [RelayCommand]
    public async Task SyncActiveAuditDomainAsync()
    {
        if (IsSyncingGoogle)
            return;

        var domain = SyncAuditDomainFilter switch
        {
            "Event" => SyncAuditDomainKind.Event,
            "Task" => SyncAuditDomainKind.Task,
            _ => SyncAuditDomainKind.Contact
        };
        var domainLabel = domain switch
        {
            SyncAuditDomainKind.Event => Strings.Schedule_TabCalendar,
            SyncAuditDomainKind.Task => Strings.Schedule_TabTasks,
            _ => Strings.Nav_Contacts
        };

        try
        {
            IsSyncingGoogle = true;
            var preCheck = await BuildActiveAuditOverviewAsync();
            if (!preCheck.HasConnectedAccounts)
            {
                StatusMessage = Strings.Mod_NoGoogleAccountConnected;
                return;
            }

            var domainConflicts = preCheck.Entries.Where(e => e.Domain == domain && e.IsConflict).ToList();
            if (domainConflicts.Count > 0)
            {
                await RefreshSyncAuditIndicatorsAsync(preCheck);
                SyncAuditStateFilter = "Conflicts";
                RebuildFilteredSyncAuditEntries();
                SelectedSyncAuditEntry = FilteredSyncAuditEntries.FirstOrDefault();
                StatusMessage = Strings.Format(Strings.Mod_DomainSyncBlockedConflictsFormat, domainLabel, domainConflicts.Count);
                return;
            }

            var currentOwner = ActiveOwnerContext;
            if (currentOwner.Kind == OwnerContextKind.Local)
            {
                StatusMessage = Strings.Mod_LocalContextDoesNotPushGoogle;
                return;
            }
            var reports = currentOwner.Kind == OwnerContextKind.Account && currentOwner.AccountId.HasValue
                ? new[] { await _googleSync.SyncDomainForAccountAsync(currentOwner.AccountId.Value, domain) }
                : await _googleSync.SyncDomainAsync(domain);
            await RefreshCurrentSectionAsync();
            var postOverview = await BuildActiveAuditOverviewAsync();
            await RefreshSyncAuditIndicatorsAsync(postOverview);

            var postDomainConflicts = postOverview.Entries.Count(e => e.Domain == domain && e.IsConflict);
            if (reports.Any(r => r.BlockedByConflicts) || postDomainConflicts > 0)
            {
                SyncAuditStateFilter = "Conflicts";
                RebuildFilteredSyncAuditEntries();
                SelectedSyncAuditEntry = FilteredSyncAuditEntries.FirstOrDefault();
                StatusMessage = Strings.Format(Strings.Mod_DomainSyncBlockedCloudConflictsFormat, domainLabel, postDomainConflicts);
                return;
            }

            var err = reports.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.ErrorMessage));
            if (err is not null)
            {
                StatusMessage = Strings.Format(Strings.Mod_DomainSyncErrorFormat, domainLabel, err.Email, err.ErrorMessage ?? Strings.Error_SyncFailedGeneric);
                return;
            }

            var pushed = reports.Sum(r => r.OutboxProcessed);
            var pulled = reports.Sum(r => r.ContactsPulled + r.EventsPulled + r.TasksPulled);
            StatusMessage = Strings.Format(Strings.Mod_DomainSyncedSummaryFormat, domainLabel, pushed, pulled);
        }
        finally
        {
            IsSyncingGoogle = false;
        }
    }

    [RelayCommand]
    public async Task CheckGoogleCloudUpdatesAsync()
    {
        if (IsSyncingGoogle)
            return;
        if (ActiveOwnerContext.Kind == OwnerContextKind.Local)
        {
            StatusMessage = Strings.Mod_LocalContextDoesNotCheckGoogle;
            return;
        }
        try
        {
            IsSyncingGoogle = true;
            var reports = ActiveOwnerContext.Kind == OwnerContextKind.Account && ActiveOwnerContext.AccountId.HasValue
                ? new[] { await _googleSync.CheckAccountCloudUpdatesOnlyAsync(ActiveOwnerContext.AccountId.Value) }
                : await _googleSync.CheckCloudUpdatesOnlyAsync();
            await LoadSyncAuditAsync();

            if (reports.Count == 0)
            {
                StatusMessage = Strings.Mod_NoGoogleAccountConnected;
                return;
            }

            var conflicts = SyncAuditConflictCount;
            var pulled = reports.Sum(r => r.ContactsPulled + r.EventsPulled + r.TasksPulled);
            if (conflicts > 0)
            {
                SyncAuditStateFilter = "Conflicts";
                RebuildFilteredSyncAuditEntries();
                SelectedSyncAuditEntry = FilteredSyncAuditEntries.FirstOrDefault();
                StatusMessage = Strings.Format(Strings.Mod_CheckDoneWithConflictsFormat, conflicts);
            }
            else
            {
                var err = reports.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.ErrorMessage));
                StatusMessage = err is not null
                    ? Strings.Format(Strings.Mod_CheckErrorFormat, err.Email, err.ErrorMessage ?? Strings.Error_SyncFailedGeneric)
                    : Strings.Format(Strings.Mod_CloudCheckedNoConflictsFormat, pulled);
            }
        }
        finally
        {
            IsSyncingGoogle = false;
        }
    }

    [RelayCommand]
    public Task PushSelectedAuditItemAsync(SyncAuditEntry? entry)
    {
        var target = entry ?? SelectedSyncAuditEntry;
        if (target is null || IsSyncingGoogle)
            return Task.CompletedTask;
        return _actionGate.TryRunAsync($"audit:push:{target.Domain}:{target.EntityId:N}", async () =>
        {
            if (IsSyncingGoogle)
                return;
            try
            {
                IsSyncingGoogle = true;
                var res = await _googleSync.PushSingleAuditEntryAsync(target);
                await LoadSyncAuditAsync();
                StatusMessage = res.IsSuccess
                    ? Strings.Format(Strings.Mod_ItemSyncedWithAccountFormat, target.Title, target.AccountEmail)
                    : res.ErrorMessage;
            }
            finally
            {
                IsSyncingGoogle = false;
            }
        });
    }

    [RelayCommand]
    public void RequestRevertAuditItem(SyncAuditEntry? entry)
    {
        var target = entry ?? SelectedSyncAuditEntry;
        if (target is null || !target.CanRevertToGoogleBase)
            return;

        OpenConfirmActionModal(
            Strings.Mod_DiscardLocalChangesTitle,
            Strings.Format(Strings.Mod_RevertToGoogleBaseBodyFormat, target.Title),
            [
                Strings.Mod_RevertToGoogleBaseBullet1,
                Strings.Mod_RevertToGoogleBaseBullet2
            ],
            Strings.Mod_RevertToOriginalButton,
            isDanger: true,
            async () =>
            {
                var res = await _googleSync.RevertLocalChangesToBaseAsync(target.Domain, target.EntityId, target.ConnectedAccountId);
                await LoadSyncAuditAsync();
                StatusMessage = res.IsSuccess
                    ? Strings.Format(Strings.Mod_RevertedToGoogleStatusFormat, target.Title)
                    : res.ErrorMessage;
            });
    }

    [RelayCommand]
    public Task KeepAuditContactLocalOnlyAsync(SyncAuditEntry? entry)
    {
        var target = entry ?? SelectedSyncAuditEntry;
        if (target is null || target.Domain != SyncAuditDomainKind.Contact)
            return Task.CompletedTask;
        return _actionGate.TryRunAsync($"audit:exclude:{target.EntityId:N}", async () =>
        {
            var res = await _googleSync.SetContactExcludeFromSyncAsync(target.EntityId, exclude: true);
            await LoadSyncAuditAsync();
            StatusMessage = res.IsSuccess
                ? Strings.Format(Strings.Mod_ContactMarkedLocalOnlyFormat, target.Title)
                : res.ErrorMessage;
        });
    }

    [RelayCommand]
    public Task ResolveConflictKeepLocalAsync(SyncAuditEntry? entry)
    {
        var target = entry ?? SelectedSyncAuditEntry;
        if (target is null || !target.IsConflict)
            return Task.CompletedTask;
        return _actionGate.TryRunAsync($"audit:resolve:{target.Domain}:{target.EntityId:N}", async () =>
        {
            var res = await _googleSync.ResolveConflictKeepLocalAsync(target.Domain, target.EntityId, target.ConnectedAccountId);
            await LoadSyncAuditAsync();
            StatusMessage = res.IsSuccess
                ? Strings.Format(Strings.Mod_ConflictResolvedKeepLocalFormat, target.Title)
                : res.ErrorMessage;
        });
    }

    [RelayCommand]
    public Task ResolveConflictUseGoogleAsync(SyncAuditEntry? entry)
    {
        var target = entry ?? SelectedSyncAuditEntry;
        if (target is null || !target.IsConflict)
            return Task.CompletedTask;
        return _actionGate.TryRunAsync($"audit:resolve:{target.Domain}:{target.EntityId:N}", async () =>
        {
            var res = await _googleSync.ResolveConflictUseRemoteAsync(target.Domain, target.EntityId, target.ConnectedAccountId);
            await LoadSyncAuditAsync();
            StatusMessage = res.IsSuccess
                ? Strings.Format(Strings.Mod_ConflictResolvedUseRemoteFormat, target.Title)
                : res.ErrorMessage;
        });
    }

    [RelayCommand]
    public Task ResolveConflictMergeAsync(SyncAuditEntry? entry)
    {
        var target = entry ?? SelectedSyncAuditEntry;
        if (target is null || !target.IsConflict)
            return Task.CompletedTask;
        return _actionGate.TryRunAsync($"audit:resolve:{target.Domain}:{target.EntityId:N}", async () =>
        {
            var res = await _googleSync.ResolveConflictMergeAsync(target.Domain, target.EntityId, target.ConnectedAccountId);
            await LoadSyncAuditAsync();
            StatusMessage = res.IsSuccess
                ? Strings.Format(Strings.Mod_ConflictMergedFormat, target.Title)
                : res.ErrorMessage;
        });
    }

    [RelayCommand]
    public async Task OpenAuditItemOriginAsync(SyncAuditEntry? entry)
    {
        var target = entry ?? SelectedSyncAuditEntry;
        if (target is null)
            return;

        switch (target.Domain)
        {
            case SyncAuditDomainKind.Contact:
                await NavigateAsync(AppSection.People);
                SelectedPerson = PeopleList.FirstOrDefault(p => p.Id == target.EntityId);
                break;
            case SyncAuditDomainKind.Event:
                ShowTasksTabInSchedule = false;
                await NavigateAsync(AppSection.Schedule);
                SelectedEvent = EventsList.FirstOrDefault(e => e.Id == target.EntityId);
                if (SelectedEvent is not null)
                {
                    OpenEditEventModal(SelectedEvent);
                }
                break;
            case SyncAuditDomainKind.Task:
                ShowTasksTabInSchedule = true;
                await NavigateAsync(AppSection.Schedule);
                SelectedTask = TasksList.FirstOrDefault(t => t.Id == target.EntityId);
                break;
        }
    }

    [RelayCommand]
    public async Task RequestDisconnectGoogleAccountAsync(ConnectedAccount? account)
    {
        if (account is null)
            return;
        if (_accountRemovalService is null)
        {
            StatusMessage = Strings.Mod_SafeAccountRemovalUnavailable;
            return;
        }
        var report = await _accountRemovalService.PreviewAsync(account.Id);
        if (report is not null)
            PresentGoogleAccountRemovalReview(report);
    }

    public async Task DisconnectGoogleAccountAsync(Guid accountId)
    {
        if (_accountRemovalService is null)
        {
            StatusMessage = Strings.Mod_SafeAccountRemovalUnavailable;
            return;
        }
        var report = await _accountRemovalService.PreviewAsync(accountId);
        if (report is not null)
            PresentGoogleAccountRemovalReview(report);
    }

    private void PresentGoogleAccountRemovalReview(AccountRemovalReport report)
    {
        var impact = new List<string>
        {
            Strings.Format(Strings.Mod_RemoveAccountImpactFormat, report.Email, report.OwnedContacts, report.OwnedEvents, report.OwnedTasks, report.MeridianOnlyRecords),
            Strings.Mod_RemoveAccountBulletGoogleUntouched,
            Strings.Mod_RemoveAccountBulletOtherPreserved
        };
        if (report.PendingCount > 0)
            impact.Insert(0,
                Strings.Format(Strings.Mod_RemoveAccountPendingDiscardFormat, report.PendingCount, report.PendingContacts, report.PendingEvents, report.PendingTasks, report.PendingPrivateRecords, report.PendingFocusTimeSegments, report.PendingTransfers, report.PendingOutboxItems, report.PendingRecordDeletions));
        OpenConfirmActionModal(
            Strings.Mod_RemoveAccountTitle,
            Strings.Format(Strings.Mod_RemoveAccountBodyFormat, report.Email),
            impact,
            report.PendingCount > 0 ? Strings.Mod_RemoveAccountDiscardButton : Strings.Mod_RemoveAccountButton,
            isDanger: true,
            async () => await ConfirmGoogleAccountRemovalAsync(report));
    }

    private async Task ConfirmGoogleAccountRemovalAsync(AccountRemovalReport approvedReport)
    {
        if (_accountRemovalService is null)
            return;
        var result = await _accountRemovalService.RemoveLocallyAsync(
            approvedReport.AccountId,
            discardPending: approvedReport.PendingCount > 0,
            approvedReport: approvedReport);
        if (!result.Removed)
        {
            if (result.NeedsDiscardConfirmation && result.Report is not null)
            {
                PresentGoogleAccountRemovalReview(result.Report);
                StatusMessage = result.Message ?? Strings.Mod_AccountRemovalImpactChanged;
            }
            else
            {
                StatusMessage = result.Message ?? Strings.Mod_AccountNotRemoved;
            }
            return;
        }
        await LoadSettingsAsync();
        await RefreshOwnerContextsAsync();
        StatusMessage = result.Message ?? Strings.Mod_AccountAndLocalRemoved;
    }

    [RelayCommand]
    public async Task RenameGoogleAccountAsync(ConnectedAccount? account)
    {
        if (account is null)
            return;
        using var db = _vaultSession.CreateDbContext();
        var current = await db.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == account.Id);
        if (current is null)
            return;
        current.UserLabel = string.IsNullOrWhiteSpace(account.UserLabel) ? null : account.UserLabel.Trim();
        await db.SaveChangesAsync();
        await RefreshOwnerContextsAsync();
        StatusMessage = Strings.Mod_AccountLabelUpdated;
    }

    [RelayCommand]
    public Task ToggleAccountMeridianBackupAsync(ConnectedAccount? account)
    {
        if (account is null)
            return Task.CompletedTask;
        var next = !account.EnableMeridianDataBackup;
        var subtitle = next
            ? Strings.Format(Strings.Mod_PrivateBackupEnableBodyFormat, account.Email)
            : Strings.Format(Strings.Mod_PrivateBackupDisableBodyFormat, account.Email);
        var bullets = next
            ? new[]
            {
                Strings.Mod_PrivateBackupEnableBullet1,
                Strings.Mod_PrivateBackupEnableBullet2
            }
            : new[]
            {
                Strings.Mod_PrivateBackupDisableBullet1,
                Strings.Mod_PrivateBackupDisableBullet2,
                Strings.Mod_PrivateBackupDisableBullet3
            };
        OpenConfirmActionModal(
            Strings.Mod_PrivateBackupTitle,
            subtitle,
            bullets,
            next ? Strings.Mod_PrivateBackupEnableButton : Strings.Mod_PrivateBackupDisableButton,
            isDanger: !next,
            async () =>
            {
                using var db = _vaultSession.CreateDbContext();
                var current = await db.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == account.Id);
                if (current is null)
                    return;
                current.EnableMeridianDataBackup = next;
                await db.SaveChangesAsync();
                await LoadSettingsAsync();
                StatusMessage = next ? Strings.Mod_PrivateBackupEnabledStatus : Strings.Mod_PrivateBackupDisabledStatus;
            });
        return Task.CompletedTask;
    }

    [RelayCommand]
    public Task ToggleAccountFinanceBackupAsync(ConnectedAccount? account) => ToggleAccountPrivateDomainAsync(
        account, "finance", Strings.Nav_Finance.ToLowerInvariant(), x => x.EnableFinanceBackup, (x, value) => x.EnableFinanceBackup = value);

    [RelayCommand]
    public Task ToggleAccountSubscriptionsBackupAsync(ConnectedAccount? account) => ToggleAccountPrivateDomainAsync(
        account, "subscriptions", Strings.Nav_Subscriptions.ToLowerInvariant(), x => x.EnableSubscriptionsBackup, (x, value) => x.EnableSubscriptionsBackup = value);

    [RelayCommand]
    public Task ToggleAccountNotesBackupAsync(ConnectedAccount? account) => ToggleAccountPrivateDomainAsync(
        account, "notes", Strings.Nav_Notes.ToLowerInvariant(), x => x.EnableNotesBackup, (x, value) => x.EnableNotesBackup = value);

    [RelayCommand]
    public Task ToggleAccountFocusTimeBackupAsync(ConnectedAccount? account) => ToggleAccountPrivateDomainAsync(
        account, "focus", Strings.Mod_DomainLabelDockTime, x => x.EnableFocusTimeBackup, (x, value) => x.EnableFocusTimeBackup = value);

    private async Task ToggleAccountPrivateDomainAsync(
        ConnectedAccount? account,
        string domainKey,
        string domainLabel,
        Func<ConnectedAccount, bool> isEnabled,
        Action<ConnectedAccount, bool> setEnabled)
    {
        if (account is null)
            return;
        using var db = _vaultSession.CreateDbContext();
        var current = await db.ConnectedAccounts.FirstOrDefaultAsync(x => x.Id == account.Id);
        if (current is null)
            return;
        var next = !isEnabled(current);
        var count = domainKey switch
        {
            "finance" => await db.FinancialObligations.CountAsync(x => x.OwnerAccountId == current.Id) +
                            await db.ExpectedIncomes.CountAsync(x => x.OwnerAccountId == current.Id) +
                            await db.PaymentAccounts.CountAsync(x => x.OwnerAccountId == current.Id) +
                            await db.Purchases.CountAsync(x => x.OwnerAccountId == current.Id) +
                            await db.BalanceSnapshots.CountAsync(x => x.OwnerAccountId == current.Id),
            "subscriptions" => await db.Subscriptions.CountAsync(x => x.OwnerAccountId == current.Id),
            "notes" => await db.Notes.CountAsync(x => x.OwnerAccountId == current.Id) + await db.NoteGroups.CountAsync(x => x.OwnerAccountId == current.Id),
            _ => await db.FocusTimeSegments.CountAsync(x => x.OwnerAccountId == current.Id)
        };
        var master = current.EnableMeridianDataBackup ? Strings.Mod_PrivateDomainGlobalEnabledNote : Strings.Mod_PrivateDomainGlobalDisabledNote;
        var subtitle = next
            ? Strings.Format(Strings.Mod_PrivateDomainEnableBodyFormat, domainLabel, current.Email)
            : Strings.Format(Strings.Mod_PrivateDomainDisableBodyFormat, domainLabel, current.Email);
        var bullets = next
            ? new[] { Strings.Format(Strings.Mod_PrivateDomainEnableBulletFormat, count), master }
            : new[]
            {
                Strings.Format(Strings.Mod_PrivateDomainDisableBullet1Format, count),
                Strings.Mod_PrivateDomainDisableBullet2,
                master
            };
        OpenConfirmActionModal(
            Strings.Format(Strings.Mod_PrivateDomainModalTitleFormat, domainLabel),
            subtitle,
            bullets,
            next ? Strings.Format(Strings.Mod_PrivateDomainEnableButtonFormat, domainLabel) : Strings.Format(Strings.Mod_PrivateDomainDisableButtonFormat, domainLabel),
            isDanger: !next,
            async () =>
            {
                using var saveDb = _vaultSession.CreateDbContext();
                var tracked = await saveDb.ConnectedAccounts.FirstOrDefaultAsync(x => x.Id == current.Id);
                if (tracked is null)
                    return;
                setEnabled(tracked, next);
                await saveDb.SaveChangesAsync();
                await LoadSettingsAsync();
                StatusMessage = next ? Strings.Format(Strings.Mod_PrivateDomainEnabledStatusFormat, domainLabel) : Strings.Format(Strings.Mod_PrivateDomainDisabledStatusFormat, domainLabel);
            });
    }

    public async Task AdjustObligationDueDateAsync(Guid obligationId, DateOnly newDueDate)
    {
        var res = await _financeService.AdjustObligationDatesAsync(obligationId, newDueDate);
        StatusMessage = res.IsSuccess ? Strings.Format(Strings.Mod_DueDateAdjustedFormat, newDueDate) : res.ErrorMessage;
        await LoadFinanceAsync();
    }

    public async Task<Result> ChangePasswordAsync(string currentPassword, string newPassword)
    {
        var res = await _vaultSession.ChangePasswordAsync(currentPassword, newPassword);
        StatusMessage = res.IsSuccess ? Strings.Mod_VaultPasswordUpdated : res.ErrorMessage;
        return res;
    }

    public async Task<Result> RestoreBackupIntoCurrentFolderAsync(string backupZipPath)
    {
        var res = await _vaultSession.RestoreBackupAsync(backupZipPath, _vaultSession.Paths);
        if (!res.IsSuccess)
        {
            StatusMessage = res.ErrorMessage;
            return res;
        }

        VaultExists = _vaultSession.Paths.VaultExists();
        StatusMessage = Strings.Mod_BackupRestoredPrompt;
        return Result.Ok();
    }

    public Result ChangeVaultDirectory(string newDirectory)
    {
        if (_vaultSession.IsVaultOpened)
        {
            return Result.Fail(Strings.Mod_CloseOrLockBeforeFolderChange);
        }

        if (!VaultPaths.CanWriteToDirectory(newDirectory))
        {
            StatusMessage = Strings.Mod_NoWritePermissionChosenFolder;
            return Result.Fail(StatusMessage);
        }

        var updated = VaultPaths.CreateDefault(newDirectory);
        _vaultSession.UpdatePaths(updated);
        VaultDirectoryDisplay = updated.DataDirectory;
        VaultExists = updated.VaultExists();
        IsLoginVaultPathRevealed = false;
        StatusMessage = Strings.Mod_VaultFolderUpdated;
        return Result.Ok();
    }

    [RelayCommand]
    public Task SettleAccountGroupFullAsync(AccountGroupSummary group)
    {
        var ids = group.Obligations.Where(o => !o.IsSettled).Select(o => o.Id).ToList();
        if (ids.Count == 0 || group.TotalRemainingCents <= 0)
            return Task.CompletedTask;
        return _actionGate.TryRunAsync($"finance:settle-group:{group.PaymentAccountId:N}", async () =>
        {
            var res = await _financeService.SettleInvoiceBatchAsync(
                ids,
                group.TotalRemainingCents,
                DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime),
                Strings.Format(Strings.Mod_InvoicePaymentNoteFormat, group.AccountName));
            StatusMessage = res.IsSuccess ? Strings.Format(Strings.Mod_InvoiceSettledStatusFormat, group.AccountName) : res.ErrorMessage;
            await LoadFinanceAsync();
        });
    }

    public static bool TryParseBrlToCents(string input, out long cents)
    {
        cents = 0;
        if (string.IsNullOrWhiteSpace(input))
            return false;
        var clean = input.Replace("R$", "", StringComparison.OrdinalIgnoreCase).Trim();
        if (string.IsNullOrWhiteSpace(clean))
            return false;

        if (clean.Contains(','))
        {
            if (decimal.TryParse(clean, NumberStyles.Number, DomainPrimitives.PtBrCulture, out var ptVal))
            {
                cents = (long)Math.Round(ptVal * 100m, MidpointRounding.AwayFromZero);
                return true;
            }
            return false;
        }

        var dotIndex = clean.LastIndexOf('.');
        if (dotIndex >= 0)
        {
            var digitsAfterDot = clean.Length - dotIndex - 1;
            var culture = digitsAfterDot is 1 or 2 ? CultureInfo.InvariantCulture : DomainPrimitives.PtBrCulture;
            if (decimal.TryParse(clean, NumberStyles.Number, culture, out var dotVal))
            {
                cents = (long)Math.Round(dotVal * 100m, MidpointRounding.AwayFromZero);
                return true;
            }
            return false;
        }

        if (decimal.TryParse(clean, NumberStyles.Number, CultureInfo.InvariantCulture, out var intVal))
        {
            cents = (long)Math.Round(intVal * 100m, MidpointRounding.AwayFromZero);
            return true;
        }
        return false;
    }
}
