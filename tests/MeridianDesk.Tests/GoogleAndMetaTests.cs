using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Google;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Import;
using MeridianDesk.Infrastructure.People;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Tests;

internal sealed class FakeGoogleAuthPort : IGoogleAuthPort
{
    private int _counter;
    public int RefreshCallCount { get; private set; }
    public Queue<OAuthTokenResult> NextAuthorizeResults { get; } = new();
    public bool SimulateAuthorizeFailure { get; set; }
    public GoogleOAuthClientCredentials? LastCredentialOverride { get; private set; }

    public Task<OAuthTokenResult> AuthorizeInteractiveAsync(IReadOnlyList<string> scopes, CancellationToken cancellationToken = default)
        => AuthorizeInteractiveAsync(scopes, credentialOverride: null, cancellationToken);

    public Task<OAuthTokenResult> AuthorizeInteractiveAsync(
        IReadOnlyList<string> scopes,
        GoogleOAuthClientCredentials? credentialOverride,
        CancellationToken cancellationToken = default)
    {
        LastCredentialOverride = credentialOverride;
        if (SimulateAuthorizeFailure)
        {
            throw new InvalidOperationException("Autorização Google recusada: access_denied");
        }
        if (NextAuthorizeResults.Count > 0)
        {
            return Task.FromResult(NextAuthorizeResults.Dequeue());
        }
        var n = Interlocked.Increment(ref _counter);
        return Task.FromResult(new OAuthTokenResult(
            $"sub-{n}", $"user{n}@gmail.com", $"Usuario {n}", $"tok-{n}", $"ref-{n}",
            DateTimeOffset.UtcNow.AddHours(1), string.Join(' ', scopes)));
    }

    public Task<OAuthTokenResult> RefreshTokenAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        RefreshCallCount++;
        return Task.FromResult(new OAuthTokenResult("sub-1", "user1@gmail.com", "Usuario 1", "new-tok", refreshToken, DateTimeOffset.UtcNow.AddHours(1), "contacts calendar tasks"));
    }
}

internal sealed class FakeGoogleSyncPort : IGoogleSyncPort
{
    public bool SimulateUnauthorized { get; set; }
    public bool SimulateAmbiguousTimeoutOnUpsert { get; set; }
    public bool SimulateAmbiguousTimeoutOnTaskUpsert { get; set; }
    public bool SimulateExpiredSyncTokenOnce { get; set; }
    public Dictionary<string, List<RemoteContactPayload>> ContactsByToken { get; } = new();
    public List<RemoteContactPayload> UpsertedContacts { get; } = [];
    public List<RemoteTaskPayload> UpsertedTasks { get; } = [];
    public List<RemoteTaskPayload> Tasks { get; } = [];
    public int DeletedTasksCount { get; private set; }
    public int UpsertedEventsCount { get; private set; }
    public int DeletedEventsCount { get; private set; }
    public List<string> FetchedContactTokens { get; } = [];
    public Dictionary<string, List<RemoteEventPayload>> EventsByCalendar { get; } = new(StringComparer.Ordinal);

    public Task<GoogleSyncPageResult<RemoteContactPayload>> FetchContactsAsync(string accessToken, string? syncToken, CancellationToken cancellationToken = default)
    {
        FetchedContactTokens.Add(accessToken);
        if (SimulateUnauthorized) throw new HttpRequestException("Unauthorized", null, HttpStatusCode.Unauthorized);
        if (SimulateExpiredSyncTokenOnce && syncToken is not null)
        {
            SimulateExpiredSyncTokenOnce = false;
            return Task.FromResult(new GoogleSyncPageResult<RemoteContactPayload>([], null, SyncTokenExpired: true));
        }

        ContactsByToken.TryGetValue(accessToken, out var list);
        return Task.FromResult(new GoogleSyncPageResult<RemoteContactPayload>(list ?? [], "sync-tok-2", false));
    }

    public Task<(string ExternalRecordId, string ETag)> UpsertContactAsync(string accessToken, string? existingResourceName, string? existingETag, RemoteContactPayload contact, CancellationToken cancellationToken = default)
    {
        if (SimulateUnauthorized) throw new HttpRequestException("Unauthorized", null, HttpStatusCode.Unauthorized);
        if (SimulateAmbiguousTimeoutOnUpsert) throw new TimeoutException("Network dropped after send.");
        UpsertedContacts.Add(contact);
        return Task.FromResult((existingResourceName ?? "people/new-1", "etag-updated-2"));
    }

    public Task<IReadOnlyList<RemoteCalendarInfo>> ListCalendarsAsync(string accessToken, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<RemoteCalendarInfo>>([new RemoteCalendarInfo("primary", "Principal", "#2563EB", false)]);

    public Task<GoogleSyncPageResult<RemoteEventPayload>> FetchEventsAsync(string accessToken, string externalCalendarId, string? syncToken, CancellationToken cancellationToken = default)
    {
        EventsByCalendar.TryGetValue(externalCalendarId, out var events);
        return Task.FromResult(new GoogleSyncPageResult<RemoteEventPayload>(events ?? [], "cal-sync-1", false));
    }

    public Task<(string ExternalEventId, string ETag)> UpsertEventAsync(string accessToken, string externalCalendarId, string? existingEventId, RemoteEventPayload payload, CancellationToken cancellationToken = default)
    {
        UpsertedEventsCount++;
        return Task.FromResult((existingEventId ?? "ev-1", "ev-etag-1"));
    }

    public Task DeleteEventAsync(string accessToken, string externalCalendarId, string externalEventId, CancellationToken cancellationToken = default)
    {
        DeletedEventsCount++;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RemoteTaskListInfo>> ListTaskListsAsync(string accessToken, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<RemoteTaskListInfo>>([new RemoteTaskListInfo("list-1", "Minhas Tarefas")]);

    public Task<IReadOnlyList<RemoteTaskPayload>> FetchTasksAsync(string accessToken, string externalTaskListId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<RemoteTaskPayload>>(Tasks.ToArray());

    public Task<(string ExternalTaskId, string ETag)> UpsertTaskAsync(string accessToken, string externalTaskListId, string? existingTaskId, RemoteTaskPayload payload, CancellationToken cancellationToken = default)
    {
        UpsertedTasks.Add(payload);
        var id = existingTaskId ?? "task-1";
        var remote = payload with { ExternalTaskId = id, ETag = "task-etag-1" };
        var existing = Tasks.FindIndex(task => task.ExternalTaskId == id);
        if (existing >= 0) Tasks[existing] = remote; else Tasks.Add(remote);
        if (SimulateAmbiguousTimeoutOnTaskUpsert && existingTaskId is null)
        {
            SimulateAmbiguousTimeoutOnTaskUpsert = false;
            throw new TimeoutException("Simulated lost task response after server commit.");
        }
        return Task.FromResult((id, "task-etag-1"));
    }

    public Task DeleteTaskAsync(string accessToken, string externalTaskListId, string externalTaskId, CancellationToken cancellationToken = default)
    {
        DeletedTasksCount++;
        return Task.CompletedTask;
    }
}

[TestClass]
public sealed class GoogleAndMetaTests
{
    private static async Task<(VaultSessionService Session, VaultPaths Paths, FakeTimeProvider Time)> CreateVaultAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_gm_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var session = new VaultSessionService(time, paths);
        var res = await session.CreateVaultAsync("SenhaGoogle1", Argon2Parameters.FastForTests);
        Assert.IsTrue(res.IsSuccess, res.ErrorMessage);
        return (session, paths, time);
    }

    private static void Cleanup(VaultSessionService session, VaultPaths paths)
    {
        session.Dispose();
        var root = Directory.GetParent(paths.DataDirectory)?.FullName;
        if (root is not null && Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task PublicContactSyncDoesNoRefreshOrHttpWhenContactsAreDisabled()
    {
        var (session, paths, time) = await CreateVaultAsync();
        try
        {
            var auth = new FakeGoogleAuthPort();
            var sync = new FakeGoogleSyncPort();
            var orchestrator = new GoogleSyncOrchestrator(session, auth, sync, time);
            var connected = await orchestrator.ConnectAccountAsync(["contacts"], enableContacts: false);
            Assert.IsTrue(connected.IsSuccess, connected.ErrorMessage);
            var account = connected.Value!;
            var personId = Guid.NewGuid();
            using (var db = session.CreateDbContext())
            {
                db.People.Add(new Person
                {
                    Id = personId,
                    OwnerAccountId = account.Id,
                    FullName = "Preservar contato",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                });
                await db.SaveChangesAsync();
            }

            var report = await orchestrator.SyncContactsForAccountAsync(account.Id, pushPending: true, pullFromGoogle: true);

            Assert.AreEqual(0, report.ContactsPulled);
            Assert.AreEqual(0, report.OutboxProcessed);
            Assert.AreEqual(0, auth.RefreshCallCount, "Disabled contact sync must return before OAuth refresh.");
            Assert.AreEqual(0, sync.FetchedContactTokens.Count, "Disabled contact sync must not call Google APIs.");
            Assert.AreEqual(0, sync.UpsertedContacts.Count);
            using var after = session.CreateDbContext();
            Assert.AreEqual("Preservar contato", (await after.People.SingleAsync(person => person.Id == personId)).FullName);
        }
        finally { Cleanup(session, paths); }
    }

    [TestMethod]
    public void MetaExportImporter_ParsesFacebookAndInstagramZipWithIncompatibleSections()
    {
        var tempZip = Path.Combine(Path.GetTempPath(), $"meta_export_{Guid.NewGuid():N}.zip");
        try
        {
            using (var zip = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                var fbEntry = zip.CreateEntry("friends/friends.json");
                using (var w = new StreamWriter(fbEntry.Open()))
                {
                    w.Write("""{"friends_v2":[{"name":"Joao Mendes","timestamp":1700000000}]}""");
                }

                var igEntry = zip.CreateEntry("followers/following.json");
                using (var w = new StreamWriter(igEntry.Open()))
                {
                    w.Write("""{"relationships_following":[{"string_list_data":[{"href":"https://instagram.com/clara.lima","value":"clara.lima"}]}]}""");
                }

                var otherEntry = zip.CreateEntry("ads/other.json");
                using (var w = new StreamWriter(otherEntry.Open()))
                {
                    w.Write("""{"unknown_section":[]}""");
                }
            }

            var parsed = MetaExportImporter.ParseFile(tempZip);
            Assert.HasCount(2, parsed.Candidates);
            Assert.HasCount(1, parsed.IncompatibleSections);
            Assert.IsTrue(parsed.RecognizedFields.Contains("Nome"));
        }
        finally
        {
            if (File.Exists(tempZip)) File.Delete(tempZip);
        }
    }

    [TestMethod]
    public async Task GoogleSync_Enforces20AccountsLimit_ReferenceMergeFlow_ConflictAndRevoked()
    {
        var (session, paths, time) = await CreateVaultAsync();
        try
        {
            var auth = new FakeGoogleAuthPort();
            var sync = new FakeGoogleSyncPort();
            var orchestrator = new GoogleSyncOrchestrator(session, auth, sync, time);

            // Connect 20 accounts
            ConnectedAccount? acc1 = null;
            ConnectedAccount? acc2 = null;
            for (var i = 1; i <= 20; i++)
            {
                var conn = await orchestrator.ConnectAccountAsync(["contacts", "calendar", "tasks"]);
                Assert.IsTrue(conn.IsSuccess, conn.ErrorMessage);
                if (i == 1) acc1 = conn.Value;
                if (i == 2) acc2 = conn.Value;
            }

            // 21st account must be rejected
            var acc21 = await orchestrator.ConnectAccountAsync(["contacts"]);
            Assert.IsFalse(acc21.IsSuccess);

            // A single-account sync must never upload records owned by another connected account.
            Guid account2OnlyPersonId;
            await using (var db = session.CreateDbContext())
            {
                var person = new Person
                {
                    OwnerAccountId = acc2!.Id,
                    FullName = "Somente conta dois",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                };
                db.People.Add(person);
                await db.SaveChangesAsync();
                account2OnlyPersonId = person.Id;
            }

            // Reference flow: Merge contact -> save fields & provenance -> push to Google -> verify synced
            Guid localId;
            await using (var db = session.CreateDbContext())
            {
                var p = new Person
                {
                    OwnerAccountId = acc1!.Id,
                    FullName = "Rafael Costa",
                    Notes = "Nota local",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                };
                p.Phones.Add(new PersonPhone { RawNumber = "+5511988881111", NormalizedE164 = "+5511988881111", IsWhatsApp = true });
                db.People.Add(p);
                await db.SaveChangesAsync();
                localId = p.Id;
            }

            var accountContexts = new ContextService(session);
            await accountContexts.SetCurrentAsync(OwnerContext.ForAccount(acc1!.Id));
            var importer = new ContactImportService(session, time, accountContexts);
            var googleCandidate = new ImportedContactCandidate(
                ContactSourceKind.GooglePeople,
                acc1.Id.ToString(),
                "people/c-rafael",
                "etag-1",
                "Rafael Costa",
                "Rafa",
                7, 15, null,
                [("+5511988881111", "Celular")],
                [("rafa@example.com", "Trabalho")],
                [], [], null);

            await importer.MergeIntoExistingAsync(
                localId,
                googleCandidate,
                new ContactMergeRequest(
                    FieldMergeChoice.KeepLocal,
                    FieldMergeChoice.UseImported,
                    FieldMergeChoice.UseImported,
                    new HashSet<string> { "5511988881111" },
                    new HashSet<string> { "rafa@example.com" },
                    new HashSet<string>(),
                    new HashSet<string>(),
                    AppendImportedNotes: false,
                    QueuePushToGoogle: true));

            // A contact from account 1 cannot be merged into an account 2 record, even in Todos.
            Guid account2PersonId;
            await using (var db = session.CreateDbContext())
            {
                var otherAccountPerson = new Person
                {
                    OwnerAccountId = acc2!.Id,
                    FullName = "Privado",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                };
                db.People.Add(otherAccountPerson);
                await db.SaveChangesAsync();
                account2PersonId = otherAccountPerson.Id;
            }
            await accountContexts.SetCurrentAsync(OwnerContext.All);
            await Assert.ThrowsAsync<InvalidOperationException>(() => importer.MergeIntoExistingAsync(
                account2PersonId,
                googleCandidate with { FullName = "Tentativa de mistura" },
                new ContactMergeRequest(
                    FieldMergeChoice.UseImported,
                    FieldMergeChoice.KeepLocal,
                    FieldMergeChoice.KeepLocal,
                    new HashSet<string>(), new HashSet<string>(), new HashSet<string>(), new HashSet<string>(),
                    AppendImportedNotes: false,
                    QueuePushToGoogle: true)));
            await using (var verifyOwnerDb = session.CreateDbContext())
            {
                Assert.AreEqual("Privado", (await verifyOwnerDb.People.SingleAsync(p => p.Id == account2PersonId)).FullName);
                Assert.IsFalse(await verifyOwnerDb.SyncOutboxItems.AnyAsync(o => o.EntityId == account2PersonId));
            }

            var report1 = await orchestrator.SyncSingleAccountAsync(acc1.Id);
            Assert.AreEqual(AccountStatus.Active, report1.Status);
            Assert.AreEqual(1, report1.OutboxProcessed);
            Assert.HasCount(1, sync.UpsertedContacts);
            Assert.AreEqual("Rafael Costa", sync.UpsertedContacts.Single().FullName);

            var report2 = await orchestrator.SyncSingleAccountAsync(acc2!.Id);
            Assert.AreEqual(1, report2.OutboxProcessed);
            Assert.HasCount(2, sync.UpsertedContacts);
            Assert.AreEqual("Somente conta dois", sync.UpsertedContacts.Last().FullName);
            Assert.IsTrue(account2OnlyPersonId != localId);

            await using (var verifyDb = session.CreateDbContext())
            {
                var prov = await verifyDb.PersonProvenances.FirstAsync(pr => pr.PersonId == localId);
                Assert.AreEqual(SyncState.Synced, prov.SyncState);
                Assert.AreEqual("etag-updated-2", prov.RemoteETag);

                // Simulate simultaneous local pending edit + remote mobile change -> preserves local and flags NeedsAttention
                prov.SyncState = SyncState.Pending;
                await verifyDb.SaveChangesAsync();
            }

            Assert.StartsWith(VaultCrypto.SecretCipherPrefix, acc1.EncryptedAccessToken!);
            var acc1PlainToken = session.UnprotectSecret(acc1.EncryptedAccessToken, VaultCrypto.GoogleAccountAccessTokenPurpose)!;
            sync.ContactsByToken[acc1PlainToken] =
            [
                new RemoteContactPayload("people/c-rafael", "etag-mobile-3", "Rafael C. Mobile", null, null, null, null, [], [], [], null)
            ];

            var reportConflict = await orchestrator.SyncSingleAccountAsync(acc1.Id);
            Assert.AreEqual(1, reportConflict.ConflictsFlagged);

            await using (var verifyDb2 = session.CreateDbContext())
            {
                var person = await verifyDb2.People.Include(p => p.Provenances).FirstAsync(p => p.Id == localId);
                Assert.AreEqual("Rafael Costa", person.FullName);
                Assert.AreEqual(SyncState.NeedsAttention, person.Provenances.Single().SyncState);
            }

            // Simulate revoked credentials
            sync.SimulateUnauthorized = true;
            var reportRevoked = await orchestrator.SyncSingleAccountAsync(acc1.Id);
            Assert.AreEqual(AccountStatus.Revoked, reportRevoked.Status);
        }
        finally
        {
            Cleanup(session, paths);
        }
    }

    [TestMethod]
    public async Task GoogleRestSyncAdapter_UpsertTaskWithDueDate_FormatsIsoUtcWithoutFormatException()
    {
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async req =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"task-1","etag":"etag-1"}""", Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var adapter = new GoogleRestSyncAdapter(http);

        var (id, etag) = await adapter.UpsertTaskAsync(
            "token-1",
            "@default",
            null,
            new RemoteTaskPayload("", "", "Pagar fatura", "Obs", new DateOnly(2026, 12, 2), false, null));

        Assert.AreEqual("task-1", id);
        Assert.AreEqual("etag-1", etag);
        Assert.IsNotNull(capturedBody);
        Assert.Contains("\"due\":\"2026-12-02T00:00:00.000Z\"", capturedBody);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request);
    }
}
