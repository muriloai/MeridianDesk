using System.Net;
using System.Text.Json;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Google;

public sealed record AccountSyncReport(
    Guid AccountId,
    string Email,
    int OutboxProcessed,
    int ContactsPulled,
    int EventsPulled,
    int TasksPulled,
    int ConflictsFlagged,
    AccountStatus Status,
    string? ErrorMessage);

public sealed class GoogleSyncOrchestrator(
    IVaultSession vaultSession,
    IGoogleAuthPort authPort,
    IGoogleSyncPort syncPort,
    TimeProvider timeProvider)
{
    public async Task<Result<ConnectedAccount>> ConnectAccountAsync(
        IReadOnlyList<string> scopes,
        string colorHex = "#2563EB",
        CancellationToken cancellationToken = default)
    {
        using var dbCheck = vaultSession.CreateDbContext();
        var currentCount = await dbCheck.ConnectedAccounts.CountAsync(
            a => a.Provider == AccountProviderKind.Google, cancellationToken);

        if (currentCount >= ConnectedAccount.MaxGoogleAccountsPerVault)
        {
            return Result<ConnectedAccount>.Fail(
                $"Limite de {ConnectedAccount.MaxGoogleAccountsPerVault} contas Google por cofre atingido.");
        }

        var tokenResult = await authPort.AuthorizeInteractiveAsync(scopes, cancellationToken);

        var existing = await dbCheck.ConnectedAccounts.FirstOrDefaultAsync(
            a => a.Provider == AccountProviderKind.Google && a.ExternalAccountId == tokenResult.ExternalAccountId,
            cancellationToken);

        if (existing is not null)
        {
            existing.Email = tokenResult.Email;
            existing.DisplayName = tokenResult.DisplayName;
            existing.EncryptedAccessToken = tokenResult.AccessToken;
            if (!string.IsNullOrWhiteSpace(tokenResult.RefreshToken))
            {
                existing.EncryptedRefreshToken = tokenResult.RefreshToken;
            }
            existing.TokenExpiresAtUtc = tokenResult.ExpiresAtUtc;
            existing.GrantedScopes = tokenResult.GrantedScopes;
            existing.Status = AccountStatus.Active;
            existing.LastError = null;
            await dbCheck.SaveChangesAsync(cancellationToken);
            return Result<ConnectedAccount>.Ok(existing);
        }

        var account = new ConnectedAccount
        {
            Provider = AccountProviderKind.Google,
            ExternalAccountId = tokenResult.ExternalAccountId,
            Email = tokenResult.Email,
            DisplayName = tokenResult.DisplayName,
            ColorHex = colorHex,
            EncryptedAccessToken = tokenResult.AccessToken,
            EncryptedRefreshToken = tokenResult.RefreshToken,
            TokenExpiresAtUtc = tokenResult.ExpiresAtUtc,
            GrantedScopes = tokenResult.GrantedScopes,
            Status = AccountStatus.Active
        };

        dbCheck.ConnectedAccounts.Add(account);
        await dbCheck.SaveChangesAsync(cancellationToken);
        return Result<ConnectedAccount>.Ok(account);
    }

    public async Task<IReadOnlyList<AccountSyncReport>> SyncAllAccountsAsync(CancellationToken cancellationToken = default)
    {
        List<Guid> accountIds;
        using (var db = vaultSession.CreateDbContext())
        {
            accountIds = await db.ConnectedAccounts
                .AsNoTracking()
                .Where(a => a.Provider == AccountProviderKind.Google)
                .Select(a => a.Id)
                .ToListAsync(cancellationToken);
        }

        var reports = new List<AccountSyncReport>(accountIds.Count);
        foreach (var id in accountIds)
        {
            reports.Add(await SyncSingleAccountAsync(id, cancellationToken));
        }
        return reports;
    }

    public async Task<AccountSyncReport> SyncSingleAccountAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null)
        {
            return new AccountSyncReport(accountId, "", 0, 0, 0, 0, 0, AccountStatus.Revoked, "Conta não encontrada.");
        }

        var outboxCount = 0;
        var contactsCount = 0;
        var eventsCount = 0;
        var tasksCount = 0;
        var conflicts = 0;

        try
        {
            var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
            var settings = await db.Settings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
            var isContactsEnabledForAccount = settings?.GoogleContactsAccountId is null || settings.GoogleContactsAccountId == account.Id;

            // 1. Process pending outbox items for this account
            var outboxItems = await db.SyncOutboxItems
                .Where(o => o.ConnectedAccountId == account.Id && o.Status == OutboxStatus.Pending)
                .ToListAsync(cancellationToken);

            foreach (var item in outboxItems.OrderBy(o => o.CreatedAtUtc))
            {
                if (!isContactsEnabledForAccount && item.OperationKind == OutboxOperationKind.UpsertContact)
                {
                    continue;
                }

                try
                {
                    await ProcessOutboxItemAsync(db, account, accessToken, item, now, cancellationToken);
                    outboxCount++;
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
                {
                    throw;
                }
                catch (TimeoutException)
                {
                    item.Status = OutboxStatus.AmbiguousNeedsReview;
                    item.LastError = "Resposta de criacao ou envio perdida. Revise antes de repetir.";
                    item.UpdatedAtUtc = now;
                }
                catch (Exception ex)
                {
                    item.AttemptCount++;
                    item.LastError = ex.Message;
                    item.UpdatedAtUtc = now;
                }
            }

            await db.SaveChangesAsync(cancellationToken);

            // 2. Pull contacts incrementally (if People scope granted and account is allowed for Contacts)
            if (isContactsEnabledForAccount &&
                (account.GrantedScopes.Contains("contacts", StringComparison.OrdinalIgnoreCase) ||
                 string.IsNullOrWhiteSpace(account.GrantedScopes)))
            {
                var peopleRes = await syncPort.FetchContactsAsync(accessToken, account.PeopleSyncToken, cancellationToken);
                if (peopleRes.SyncTokenExpired)
                {
                    account.PeopleSyncToken = null;
                    peopleRes = await syncPort.FetchContactsAsync(accessToken, null, cancellationToken);
                }

                foreach (var remote in peopleRes.Items)
                {
                    var conflict = await ReconcileRemoteContactAsync(db, account, remote, now, cancellationToken);
                    if (conflict) conflicts++;
                    contactsCount++;
                }
                account.PeopleSyncToken = peopleRes.NextSyncToken ?? account.PeopleSyncToken;
            }

            // 3. Pull calendars and events
            if (account.GrantedScopes.Contains("calendar", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(account.GrantedScopes))
            {
                var remoteCalendars = await syncPort.ListCalendarsAsync(accessToken, cancellationToken);
                foreach (var rc in remoteCalendars)
                {
                    var cal = await db.CalendarSources.FirstOrDefaultAsync(
                        c => c.ConnectedAccountId == account.Id && c.ExternalCalendarId == rc.ExternalCalendarId,
                        cancellationToken);

                    if (cal is null)
                    {
                        cal = new CalendarSource
                        {
                            ConnectedAccountId = account.Id,
                            ExternalCalendarId = rc.ExternalCalendarId,
                            Name = rc.Name,
                            ColorHex = rc.ColorHex,
                            IsReadOnly = rc.IsReadOnly
                        };
                        db.CalendarSources.Add(cal);
                        await db.SaveChangesAsync(cancellationToken);
                    }
                    else
                    {
                        cal.Name = rc.Name;
                        cal.IsReadOnly = rc.IsReadOnly;
                    }

                    var evPage = await syncPort.FetchEventsAsync(accessToken, cal.ExternalCalendarId, cal.SyncToken, cancellationToken);
                    if (evPage.SyncTokenExpired)
                    {
                        cal.SyncToken = null;
                        evPage = await syncPort.FetchEventsAsync(accessToken, cal.ExternalCalendarId, null, cancellationToken);
                    }

                    foreach (var re in evPage.Items)
                    {
                        var conflict = await ReconcileRemoteEventAsync(db, cal, re, now, cancellationToken);
                        if (conflict) conflicts++;
                        eventsCount++;
                    }
                    cal.SyncToken = evPage.NextSyncToken ?? cal.SyncToken;
                }
            }

            // 4. Pull task lists and tasks
            if (account.GrantedScopes.Contains("tasks", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(account.GrantedScopes))
            {
                var remoteLists = await syncPort.ListTaskListsAsync(accessToken, cancellationToken);
                foreach (var rl in remoteLists)
                {
                    var list = await db.TaskListSources.FirstOrDefaultAsync(
                        l => l.ConnectedAccountId == account.Id && l.ExternalTaskListId == rl.ExternalTaskListId,
                        cancellationToken);

                    if (list is null)
                    {
                        list = new TaskListSource
                        {
                            ConnectedAccountId = account.Id,
                            ExternalTaskListId = rl.ExternalTaskListId,
                            Name = rl.Name
                        };
                        db.TaskListSources.Add(list);
                        await db.SaveChangesAsync(cancellationToken);
                    }
                    else
                    {
                        list.Name = rl.Name;
                    }

                    var remoteTasks = await syncPort.FetchTasksAsync(accessToken, list.ExternalTaskListId, cancellationToken);
                    foreach (var rt in remoteTasks)
                    {
                        var conflict = await ReconcileRemoteTaskAsync(db, list, rt, now, cancellationToken);
                        if (conflict) conflicts++;
                        tasksCount++;
                    }
                }
            }

            account.Status = AccountStatus.Active;
            account.LastSyncAtUtc = now;
            account.LastError = null;
            await db.SaveChangesAsync(cancellationToken);

            return new AccountSyncReport(
                account.Id, account.Email, outboxCount, contactsCount, eventsCount, tasksCount, conflicts,
                AccountStatus.Active, null);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            account.Status = AccountStatus.Revoked;
            account.LastError = "Credencial revogada ou expirada. Reautorize a conta.";
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(
                account.Id, account.Email, outboxCount, contactsCount, eventsCount, tasksCount, conflicts,
                AccountStatus.Revoked, account.LastError);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == (HttpStatusCode)429)
        {
            account.Status = AccountStatus.RateLimited;
            account.LastError = "Limite de requisições da API Google atingido para esta conta.";
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(
                account.Id, account.Email, outboxCount, contactsCount, eventsCount, tasksCount, conflicts,
                AccountStatus.RateLimited, account.LastError);
        }
        catch (Exception ex)
        {
            account.LastError = ex.Message;
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(
                account.Id, account.Email, outboxCount, contactsCount, eventsCount, tasksCount, conflicts,
                account.Status, ex.Message);
        }
    }

    public async Task<AccountSyncReport> SyncContactsForAccountAsync(
        Guid accountId,
        IReadOnlyCollection<Guid>? specificPersonIds = null,
        bool pushPending = true,
        bool pullFromGoogle = true,
        CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null)
        {
            return new AccountSyncReport(accountId, "", 0, 0, 0, 0, 0, AccountStatus.Revoked, "Conta não encontrada.");
        }

        var pushed = 0;
        var pulled = 0;
        var conflicts = 0;
        var accIdStr = account.Id.ToString();

        try
        {
            var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);

            if (pushPending)
            {
                var allPeople = await db.People
                    .Include(p => p.Phones)
                    .Include(p => p.Emails)
                    .Include(p => p.Addresses)
                    .Include(p => p.Provenances)
                    .ToListAsync(cancellationToken);

                var targets = specificPersonIds is { Count: > 0 }
                    ? allPeople.Where(p => specificPersonIds.Contains(p.Id)).ToList()
                    : allPeople.Where(p =>
                    {
                        var prov = p.Provenances.FirstOrDefault(pr =>
                            pr.SourceKind == ContactSourceKind.GooglePeople &&
                            pr.ExternalAccountId == accIdStr);
                        return prov is null || prov.SyncState == SyncState.Pending;
                    }).ToList();

                foreach (var person in targets)
                {
                    var prov = person.Provenances.FirstOrDefault(p =>
                        p.SourceKind == ContactSourceKind.GooglePeople &&
                        p.ExternalAccountId == accIdStr);

                    var payload = new RemoteContactPayload(
                        prov?.ExternalRecordId ?? "",
                        prov?.RemoteETag ?? "",
                        person.FullName,
                        person.Nickname,
                        person.BirthdayMonth,
                        person.BirthdayDay,
                        person.BirthdayYear,
                        person.Phones.Select(p => (p.NormalizedE164 ?? p.RawNumber, p.Label)).ToList(),
                        person.Emails.Select(e => (e.Email, e.Label)).ToList(),
                        person.Addresses.Select(a => (a.AddressText, a.Label)).ToList(),
                        person.Notes);

                    var (extId, newEtag) = await syncPort.UpsertContactAsync(
                        accessToken, prov?.ExternalRecordId, prov?.RemoteETag, payload, cancellationToken);

                    if (prov is null)
                    {
                        person.Provenances.Add(new PersonProvenance
                        {
                            PersonId = person.Id,
                            SourceKind = ContactSourceKind.GooglePeople,
                            ExternalAccountId = accIdStr,
                            ExternalRecordId = extId,
                            RemoteETag = newEtag,
                            SyncState = SyncState.Synced,
                            LastSyncedAtUtc = now
                        });
                    }
                    else
                    {
                        prov.ExternalRecordId = extId;
                        prov.RemoteETag = newEtag;
                        prov.SyncState = SyncState.Synced;
                        prov.ConflictSummary = null;
                        prov.LastSyncedAtUtc = now;
                    }

                    var pendingOutbox = await db.SyncOutboxItems
                        .Where(o => o.ConnectedAccountId == account.Id &&
                                    o.OperationKind == OutboxOperationKind.UpsertContact &&
                                    o.EntityId == person.Id &&
                                    o.Status == OutboxStatus.Pending)
                        .ToListAsync(cancellationToken);
                    foreach (var ob in pendingOutbox)
                    {
                        ob.Status = OutboxStatus.Completed;
                        ob.UpdatedAtUtc = now;
                    }

                    pushed++;
                }

                await db.SaveChangesAsync(cancellationToken);
            }

            if (pullFromGoogle &&
                (account.GrantedScopes.Contains("contacts", StringComparison.OrdinalIgnoreCase) ||
                 string.IsNullOrWhiteSpace(account.GrantedScopes)))
            {
                var peopleRes = await syncPort.FetchContactsAsync(accessToken, account.PeopleSyncToken, cancellationToken);
                if (peopleRes.SyncTokenExpired)
                {
                    account.PeopleSyncToken = null;
                    peopleRes = await syncPort.FetchContactsAsync(accessToken, null, cancellationToken);
                }

                foreach (var remote in peopleRes.Items)
                {
                    var conflict = await ReconcileRemoteContactAsync(db, account, remote, now, cancellationToken);
                    if (conflict) conflicts++;
                    pulled++;
                }

                account.PeopleSyncToken = peopleRes.NextSyncToken ?? account.PeopleSyncToken;
            }

            account.Status = AccountStatus.Active;
            account.LastSyncAtUtc = now;
            account.LastError = null;
            await db.SaveChangesAsync(cancellationToken);

            return new AccountSyncReport(
                account.Id, account.Email, pushed, pulled, 0, 0, conflicts,
                AccountStatus.Active, null);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            account.Status = AccountStatus.Revoked;
            account.LastError = "Credencial revogada ou expirada. Reautorize a conta.";
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(account.Id, account.Email, pushed, pulled, 0, 0, conflicts, AccountStatus.Revoked, account.LastError);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == (HttpStatusCode)429)
        {
            account.Status = AccountStatus.RateLimited;
            account.LastError = "Limite de requisições da API Google atingido para esta conta.";
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(account.Id, account.Email, pushed, pulled, 0, 0, conflicts, AccountStatus.RateLimited, account.LastError);
        }
        catch (Exception ex)
        {
            account.LastError = ex.Message;
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(account.Id, account.Email, pushed, pulled, 0, 0, conflicts, account.Status, ex.Message);
        }
    }

    private async Task<string> EnsureValidAccessTokenAsync(ConnectedAccount account, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(account.EncryptedAccessToken) &&
            account.TokenExpiresAtUtc.HasValue &&
            account.TokenExpiresAtUtc.Value > timeProvider.GetUtcNow().AddMinutes(2))
        {
            return account.EncryptedAccessToken;
        }

        if (string.IsNullOrWhiteSpace(account.EncryptedRefreshToken))
        {
            throw new HttpRequestException("Refresh token ausente.", null, HttpStatusCode.Unauthorized);
        }

        var refreshed = await authPort.RefreshTokenAsync(account.EncryptedRefreshToken, cancellationToken);
        account.EncryptedAccessToken = refreshed.AccessToken;
        account.TokenExpiresAtUtc = refreshed.ExpiresAtUtc;
        return refreshed.AccessToken;
    }

    private async Task ProcessOutboxItemAsync(
        Persistence.MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        SyncOutboxItem item,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        switch (item.OperationKind)
        {
            case OutboxOperationKind.UpsertContact:
            {
                var person = await db.People
                    .Include(p => p.Phones)
                    .Include(p => p.Emails)
                    .Include(p => p.Addresses)
                    .Include(p => p.Provenances)
                    .FirstOrDefaultAsync(p => p.Id == item.EntityId, cancellationToken);

                if (person is null)
                {
                    item.Status = OutboxStatus.Completed;
                    return;
                }

                var prov = person.Provenances.FirstOrDefault(p =>
                    p.SourceKind == ContactSourceKind.GooglePeople &&
                    p.ExternalAccountId == account.Id.ToString());

                var payload = new RemoteContactPayload(
                    prov?.ExternalRecordId ?? "",
                    prov?.RemoteETag ?? "",
                    person.FullName,
                    person.Nickname,
                    person.BirthdayMonth,
                    person.BirthdayDay,
                    person.BirthdayYear,
                    person.Phones.Select(p => (p.NormalizedE164 ?? p.RawNumber, p.Label)).ToList(),
                    person.Emails.Select(e => (e.Email, e.Label)).ToList(),
                    person.Addresses.Select(a => (a.AddressText, a.Label)).ToList(),
                    person.Notes);

                var (extId, newEtag) = await syncPort.UpsertContactAsync(
                    accessToken, prov?.ExternalRecordId, prov?.RemoteETag, payload, cancellationToken);

                if (prov is null)
                {
                    person.Provenances.Add(new PersonProvenance
                    {
                        PersonId = person.Id,
                        SourceKind = ContactSourceKind.GooglePeople,
                        ExternalAccountId = account.Id.ToString(),
                        ExternalRecordId = extId,
                        RemoteETag = newEtag,
                        SyncState = SyncState.Synced,
                        LastSyncedAtUtc = now
                    });
                }
                else
                {
                    prov.ExternalRecordId = extId;
                    prov.RemoteETag = newEtag;
                    prov.SyncState = SyncState.Synced;
                    prov.ConflictSummary = null;
                    prov.LastSyncedAtUtc = now;
                }

                item.Status = OutboxStatus.Completed;
                item.UpdatedAtUtc = now;
                break;
            }
            case OutboxOperationKind.UpsertEvent:
            {
                var ev = await db.ScheduleEvents.FirstOrDefaultAsync(e => e.Id == item.EntityId, cancellationToken);
                if (ev?.CalendarSourceId is null) { item.Status = OutboxStatus.Completed; return; }
                var cal = await db.CalendarSources.FirstAsync(c => c.Id == ev.CalendarSourceId, cancellationToken);
                if (cal.IsReadOnly) { item.Status = OutboxStatus.Failed; item.LastError = "Agenda somente leitura."; return; }

                var (extId, etag) = await syncPort.UpsertEventAsync(
                    accessToken, cal.ExternalCalendarId, ev.ExternalEventId,
                    new RemoteEventPayload(ev.ExternalEventId ?? "", ev.RecurringEventId, ev.RemoteETag ?? "",
                        ev.Title, ev.Description, ev.Location, ev.StartAtUtc, ev.EndAtUtc, ev.TimeZoneId,
                        ev.IsAllDay, ev.AllDayStartDate, ev.AllDayEndDate, ev.IsCancelled),
                    cancellationToken);

                ev.ExternalEventId = extId;
                ev.RemoteETag = etag;
                ev.SyncState = SyncState.Synced;
                item.Status = OutboxStatus.Completed;
                item.UpdatedAtUtc = now;
                break;
            }
            case OutboxOperationKind.DeleteEvent:
            {
                var payload = JsonSerializer.Deserialize<DeleteRemoteRef>(item.PayloadJson);
                if (payload is not null)
                {
                    await syncPort.DeleteEventAsync(accessToken, payload.ContainerExternalId, payload.ItemExternalId, cancellationToken);
                }
                item.Status = OutboxStatus.Completed;
                item.UpdatedAtUtc = now;
                break;
            }
            case OutboxOperationKind.UpsertTask:
            {
                var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == item.EntityId, cancellationToken);
                if (task?.TaskListSourceId is null) { item.Status = OutboxStatus.Completed; return; }
                var list = await db.TaskListSources.FirstAsync(l => l.Id == task.TaskListSourceId, cancellationToken);

                var (extId, etag) = await syncPort.UpsertTaskAsync(
                    accessToken, list.ExternalTaskListId, task.ExternalTaskId,
                    new RemoteTaskPayload(task.ExternalTaskId ?? "", task.RemoteETag ?? "",
                        task.Title, task.Notes, task.DueDate, task.IsCompleted, task.CompletedAtUtc),
                    cancellationToken);

                task.ExternalTaskId = extId;
                task.RemoteETag = etag;
                task.SyncState = SyncState.Synced;
                item.Status = OutboxStatus.Completed;
                item.UpdatedAtUtc = now;
                break;
            }
            case OutboxOperationKind.DeleteTask:
            {
                var payload = JsonSerializer.Deserialize<DeleteRemoteRef>(item.PayloadJson);
                if (payload is not null)
                {
                    await syncPort.DeleteTaskAsync(accessToken, payload.ContainerExternalId, payload.ItemExternalId, cancellationToken);
                }
                item.Status = OutboxStatus.Completed;
                item.UpdatedAtUtc = now;
                break;
            }
        }
    }

    private static async Task<bool> ReconcileRemoteContactAsync(
        Persistence.MeridianDeskDbContext db,
        ConnectedAccount account,
        RemoteContactPayload remote,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var accIdStr = account.Id.ToString();
        var prov = await db.PersonProvenances.FirstOrDefaultAsync(
            p => p.SourceKind == ContactSourceKind.GooglePeople &&
                 p.ExternalAccountId == accIdStr &&
                 p.ExternalRecordId == remote.ExternalRecordId,
            cancellationToken);

        if (prov is null)
        {
            var newPerson = new Person
            {
                FullName = string.IsNullOrWhiteSpace(remote.FullName) ? "Sem nome" : remote.FullName,
                Nickname = remote.Nickname,
                BirthdayMonth = remote.BirthdayMonth,
                BirthdayDay = remote.BirthdayDay,
                BirthdayYear = remote.BirthdayYear,
                Notes = remote.Notes,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            foreach (var (num, label) in remote.Phones)
            {
                var (norm, fix) = PhoneNormalizer.Normalize(num);
                newPerson.Phones.Add(new PersonPhone
                {
                    PersonId = newPerson.Id,
                    RawNumber = num,
                    NormalizedE164 = norm,
                    Label = label,
                    IsWhatsApp = string.Equals(label, "Celular", StringComparison.OrdinalIgnoreCase),
                    NeedsRegionCorrection = fix
                });
            }
            foreach (var (email, label) in remote.Emails)
            {
                newPerson.Emails.Add(new PersonEmail { PersonId = newPerson.Id, Email = email, NormalizedEmail = PhoneNormalizer.NormalizeEmail(email), Label = label });
            }
            foreach (var (addr, label) in remote.Addresses)
            {
                newPerson.Addresses.Add(new PersonAddress { PersonId = newPerson.Id, AddressText = addr, Label = label });
            }
            newPerson.Provenances.Add(new PersonProvenance
            {
                PersonId = newPerson.Id,
                SourceKind = ContactSourceKind.GooglePeople,
                ExternalAccountId = accIdStr,
                ExternalRecordId = remote.ExternalRecordId,
                RemoteETag = remote.ETag,
                SyncState = SyncState.Synced,
                LastSyncedAtUtc = now
            });
            db.People.Add(newPerson);
            return false;
        }

        // Check if both local and remote changed
        if (prov.SyncState == SyncState.Pending && !string.Equals(prov.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            prov.SyncState = SyncState.NeedsAttention;
            prov.ConflictSummary = $"Alteração simultânea no Google ({remote.FullName}). Edição local preservada.";
            return true;
        }

        if (prov.SyncState == SyncState.Synced && !string.Equals(prov.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            var person = await db.People
                .Include(p => p.Phones)
                .Include(p => p.Emails)
                .Include(p => p.Addresses)
                .FirstAsync(p => p.Id == prov.PersonId, cancellationToken);
            person.FullName = string.IsNullOrWhiteSpace(remote.FullName) ? person.FullName : remote.FullName;
            person.Nickname = remote.Nickname ?? person.Nickname;
            person.BirthdayMonth = remote.BirthdayMonth ?? person.BirthdayMonth;
            person.BirthdayDay = remote.BirthdayDay ?? person.BirthdayDay;
            person.BirthdayYear = remote.BirthdayYear ?? person.BirthdayYear;
            person.Notes = remote.Notes ?? person.Notes;

            if (remote.Phones.Count > 0)
            {
                person.Phones.Clear();
                foreach (var (num, label) in remote.Phones)
                {
                    var (norm, fix) = PhoneNormalizer.Normalize(num);
                    person.Phones.Add(new PersonPhone
                    {
                        PersonId = person.Id,
                        RawNumber = num,
                        NormalizedE164 = norm,
                        Label = label,
                        IsWhatsApp = string.Equals(label, "Celular", StringComparison.OrdinalIgnoreCase),
                        NeedsRegionCorrection = fix
                    });
                }
            }

            if (remote.Emails.Count > 0)
            {
                person.Emails.Clear();
                foreach (var (email, label) in remote.Emails)
                {
                    person.Emails.Add(new PersonEmail
                    {
                        PersonId = person.Id,
                        Email = email,
                        NormalizedEmail = PhoneNormalizer.NormalizeEmail(email),
                        Label = label
                    });
                }
            }

            if (remote.Addresses.Count > 0)
            {
                person.Addresses.Clear();
                foreach (var (addr, label) in remote.Addresses)
                {
                    person.Addresses.Add(new PersonAddress
                    {
                        PersonId = person.Id,
                        AddressText = addr,
                        Label = label
                    });
                }
            }

            person.UpdatedAtUtc = now;
            prov.RemoteETag = remote.ETag;
            prov.LastSyncedAtUtc = now;
        }

        return false;
    }

    private static async Task<bool> ReconcileRemoteEventAsync(
        Persistence.MeridianDeskDbContext db,
        CalendarSource cal,
        RemoteEventPayload remote,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var ev = await db.ScheduleEvents.FirstOrDefaultAsync(
            e => e.CalendarSourceId == cal.Id && e.ExternalEventId == remote.ExternalEventId,
            cancellationToken);

        if (ev is null)
        {
            db.ScheduleEvents.Add(new ScheduleEvent
            {
                CalendarSourceId = cal.Id,
                ExternalEventId = remote.ExternalEventId,
                RecurringEventId = remote.RecurringEventId,
                RemoteETag = remote.ETag,
                Title = remote.Title,
                Description = remote.Description,
                Location = remote.Location,
                StartAtUtc = remote.StartAtUtc,
                EndAtUtc = remote.EndAtUtc,
                TimeZoneId = remote.TimeZoneId,
                IsAllDay = remote.IsAllDay,
                AllDayStartDate = remote.AllDayStartDate,
                AllDayEndDate = remote.AllDayEndDate,
                IsCancelled = remote.IsCancelled,
                SyncState = SyncState.Synced,
                UpdatedAtUtc = now
            });
            return false;
        }

        if (ev.SyncState == SyncState.Pending && !string.Equals(ev.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            ev.SyncState = SyncState.NeedsAttention;
            ev.ConflictSummary = "Evento alterado localmente e no Google. Edicao local preservada.";
            return true;
        }

        if (ev.SyncState == SyncState.Synced && !string.Equals(ev.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            ev.Title = remote.Title;
            ev.Description = remote.Description;
            ev.Location = remote.Location;
            ev.StartAtUtc = remote.StartAtUtc;
            ev.EndAtUtc = remote.EndAtUtc;
            ev.TimeZoneId = remote.TimeZoneId;
            ev.IsAllDay = remote.IsAllDay;
            ev.AllDayStartDate = remote.AllDayStartDate;
            ev.AllDayEndDate = remote.AllDayEndDate;
            ev.IsCancelled = remote.IsCancelled;
            ev.RemoteETag = remote.ETag;
            ev.UpdatedAtUtc = now;
        }

        return false;
    }

    private static async Task<bool> ReconcileRemoteTaskAsync(
        Persistence.MeridianDeskDbContext db,
        TaskListSource list,
        RemoteTaskPayload remote,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var task = await db.TodoTasks.FirstOrDefaultAsync(
            t => t.TaskListSourceId == list.Id && t.ExternalTaskId == remote.ExternalTaskId,
            cancellationToken);

        if (task is null)
        {
            db.TodoTasks.Add(new TodoTask
            {
                TaskListSourceId = list.Id,
                ExternalTaskId = remote.ExternalTaskId,
                RemoteETag = remote.ETag,
                Title = remote.Title,
                Notes = remote.Notes,
                DueDate = remote.DueDate,
                IsCompleted = remote.IsCompleted,
                CompletedAtUtc = remote.CompletedAtUtc,
                SyncState = SyncState.Synced,
                UpdatedAtUtc = now
            });
            return false;
        }

        if (task.SyncState == SyncState.Pending && !string.Equals(task.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            task.SyncState = SyncState.NeedsAttention;
            task.ConflictSummary = "Tarefa alterada localmente e no Google. Edicao local preservada.";
            return true;
        }

        if (task.SyncState == SyncState.Synced && !string.Equals(task.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            task.Title = remote.Title;
            task.Notes = remote.Notes;
            task.DueDate = remote.DueDate;
            task.IsCompleted = remote.IsCompleted;
            task.CompletedAtUtc = remote.CompletedAtUtc;
            task.RemoteETag = remote.ETag;
            task.UpdatedAtUtc = now;
        }

        return false;
    }

    private sealed record DeleteRemoteRef(string ContainerExternalId, string ItemExternalId);
}
