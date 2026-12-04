using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Alerts;
using MeridianDesk.Infrastructure.People;
using MeridianDesk.Infrastructure.Today;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Tests;

internal sealed class FakeTimeProvider(DateTimeOffset initialUtc) : TimeProvider
{
    private DateTimeOffset _utcNow = initialUtc;
    public void SetUtcNow(DateTimeOffset value) => _utcNow = value;
    public void AdvanceDays(int days) => _utcNow = _utcNow.AddDays(days);
    public override DateTimeOffset GetUtcNow() => _utcNow;
}

[TestClass]
public sealed class PeopleAndAlertsTests
{
    private static async Task<(VaultSessionService Session, VaultPaths Paths, FakeTimeProvider Time)> CreateOpenedVaultAsync(DateTimeOffset startUtc)
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_pa_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(startUtc);
        var session = new VaultSessionService(time, paths);
        var res = await session.CreateVaultAsync("Teste123", Argon2Parameters.FastForTests);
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
    public async Task SubscriptionReminderOffsetsCreateDistinctDeduplicatedOccurrences()
    {
        var (session, paths, time) = await CreateOpenedVaultAsync(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        try
        {
            Guid subscriptionId;
            using (var db = session.CreateDbContext())
            {
                var subscription = new SubscriptionItem
                {
                    ServiceName = "Serviço recorrente",
                    NextRenewalDate = new DateOnly(2026, 7, 1),
                    ReminderOffsetsDaysJson = "[30,7,0]",
                    LeadDays = 30,
                    UpdatedAtUtc = time.GetUtcNow()
                };
                db.Subscriptions.Add(subscription);
                await db.SaveChangesAsync();
                subscriptionId = subscription.Id;
            }

            var engine = new AlertEngineService(session, time);
            foreach (var (date, offset) in new[]
            {
                (new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero), 30),
                (new DateTimeOffset(2026, 6, 24, 12, 0, 0, TimeSpan.Zero), 7),
                (new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero), 0)
            })
            {
                time.SetUtcNow(date);
                var active = await engine.ReconcileAndDeliverAsync(deliverExternal: false);
                var occurrence = active.Single(alert => alert.SourceEntityId == subscriptionId);
                StringAssert.EndsWith(occurrence.StableKey, $":{offset}");
                var repeated = await engine.ReconcileAndDeliverAsync(deliverExternal: false);
                Assert.AreEqual(1, repeated.Count(alert => alert.SourceEntityId == subscriptionId));
            }
        }
        finally { Cleanup(session, paths); }
    }

    [TestMethod]
    public void PhoneNormalizer_BuildsWhatsAppUriAndFlagsIncompleteNumbers()
    {
        var complete = new PersonPhone { RawNumber = "+55 (11) 99888-7766", NormalizedE164 = "+5511998887766", IsWhatsApp = true, NeedsRegionCorrection = false };
        var uriResult = PhoneNormalizer.TryBuildWhatsAppUri(complete);
        Assert.IsTrue(uriResult.IsSuccess);
        Assert.AreEqual("https://wa.me/5511998887766", uriResult.Value!.ToString());

        var (_, needsFix) = PhoneNormalizer.Normalize("11 99888-7766");
        Assert.IsTrue(needsFix);

        var incomplete = new PersonPhone { RawNumber = "99888-7766", IsWhatsApp = true, NeedsRegionCorrection = true };
        var failResult = PhoneNormalizer.TryBuildWhatsAppUri(incomplete);
        Assert.IsFalse(failResult.IsSuccess);
    }

    [TestMethod]
    public async Task Import90People_HomonymsSharedPhoneAndReimportDoNotDuplicate()
    {
        var (session, paths, time) = await CreateOpenedVaultAsync(new DateTimeOffset(2026, 5, 10, 12, 0, 0, TimeSpan.Zero));
        try
        {
            // Seed 90 people + homonym + shared phone
            using (var db = session.CreateDbContext())
            {
                for (var i = 1; i <= 90; i++)
                {
                    var p = new Person
                    {
                        FullName = i == 1 ? "Maria Oliveira" : $"Contato Ficticio {i:D2}",
                        Notes = i == 1 ? "Observacao local importante" : null,
                        BirthdayMonth = 5,
                        BirthdayDay = 10,
                        CreatedAtUtc = time.GetUtcNow(),
                        UpdatedAtUtc = time.GetUtcNow()
                    };
                    p.Phones.Add(new PersonPhone
                    {
                        PersonId = p.Id,
                        RawNumber = $"+551199990{i:D4}",
                        NormalizedE164 = $"+551199990{i:D4}",
                        IsWhatsApp = true
                    });
                    db.People.Add(p);
                }

                // Second person sharing a landline phone
                var shared = new Person
                {
                    FullName = "Jose Oliveira",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                };
                shared.Phones.Add(new PersonPhone { PersonId = shared.Id, RawNumber = "+551133334444", NormalizedE164 = "+551133334444" });
                var maria = db.People.Local.First(x => x.FullName == "Maria Oliveira");
                maria.Phones.Add(new PersonPhone { PersonId = maria.Id, RawNumber = "+551133334444", NormalizedE164 = "+551133334444" });

                db.People.Add(shared);
                await db.SaveChangesAsync();
            }

            var googleAccountId = Guid.NewGuid().ToString();
            var importService = new ContactImportService(session, time);
            var candidates = new List<ImportedContactCandidate>
            {
                new(ContactSourceKind.MetaFacebook, "fb-1", "ext-homonym", null, "Maria Oliveira", "Mari", 5, 11, null,
                    [], [], [], [("Facebook", "https://facebook.com/mari", "ext-homonym")], null),
                new(ContactSourceKind.MetaInstagram, "ig-1", "ext-shared", null, "Pedro Oliveira", null, null, null, null,
                    [("+551133334444", "Casa")], [], [], [("Instagram", "@pedro", "ext-shared")], null),
                new(ContactSourceKind.GooglePeople, googleAccountId, "people/c1", "etag-1", "Maria Oliveira", "Mari", 5, 10, 1990,
                    [("+5511999900001", "Celular")], [("maria@example.com", "Pessoal")], [], [], "Nota remota")
            };

            var preview = await importService.EvaluateImportAsync("Mixed", ["Nome", "Telefone"], [], candidates);
            Assert.AreEqual(3, preview.PossibleDuplicateCount);

            // Merge Google candidate into Maria Oliveira preserving local notes
            Guid mariaId;
            await using (var lookupDb = session.CreateDbContext())
            {
                mariaId = (await lookupDb.People.FirstAsync(p => p.FullName == "Maria Oliveira")).Id;
            }
            await importService.MergeIntoExistingAsync(
                mariaId,
                candidates[2],
                new ContactMergeRequest(
                    FieldMergeChoice.KeepLocal,
                    FieldMergeChoice.UseImported,
                    FieldMergeChoice.UseImported,
                    new HashSet<string> { "5511999900001" },
                    new HashSet<string> { "maria@example.com" },
                    new HashSet<string>(),
                    new HashSet<string>(),
                    AppendImportedNotes: false,
                    QueuePushToGoogle: true));

            // Keep homonym separate
            await importService.KeepSeparateAsync(candidates[0]);

            // Re-evaluating the same batch must recognize both as existing links and create 0 new people
            var preview2 = await importService.EvaluateImportAsync("Mixed", ["Nome", "Telefone"], [], candidates);
            Assert.AreEqual(2, preview2.ExistingLinkCount);
            Assert.AreEqual(0, preview2.NewCount);

            using var verifyDb = session.CreateDbContext();
            var mergedMaria = await verifyDb.People.Include(p => p.Provenances).Include(p => p.Emails).FirstAsync(p => p.Id == mariaId);
            Assert.AreEqual("Observacao local importante", mergedMaria.Notes);
            Assert.IsTrue(mergedMaria.Emails.Any(e => e.NormalizedEmail == "maria@example.com"));
            Assert.IsTrue(mergedMaria.Provenances.Any(pr => pr.SourceKind == ContactSourceKind.GooglePeople && pr.SyncState == SyncState.Pending));
            Assert.AreEqual(1, await verifyDb.SyncOutboxItems.CountAsync());
        }
        finally
        {
            Cleanup(session, paths);
        }
    }

    [TestMethod]
    public async Task Birthdays_LeapYearYesterdayWeekTurnDismissAndPurgeWork()
    {
        // Monday 2026-03-02 (non-leap year): yesterday is Sunday 2026-03-01 (previous week!)
        var (session, paths, time) = await CreateOpenedVaultAsync(new DateTimeOffset(2026, 3, 2, 12, 0, 0, TimeSpan.Zero));
        try
        {
            Guid leapPersonId;
            Guid sundayPersonId;
            using (var db = session.CreateDbContext())
            {
                var leap = new Person
                {
                    FullName = "Nascido Bissexto",
                    BirthdayMonth = 2,
                    BirthdayDay = 29,
                    BirthdayYear = null,
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                };
                var sunday = new Person
                {
                    FullName = "Domingo Virada",
                    BirthdayMonth = 3,
                    BirthdayDay = 1,
                    BirthdayYear = 1995,
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                };
                db.People.AddRange(leap, sunday);
                await db.SaveChangesAsync();
                leapPersonId = leap.Id;
                sundayPersonId = sunday.Id;
            }

            // On 2026-02-28 (non-leap year), Feb 29 birthday must trigger on Feb 28
            time.SetUtcNow(new DateTimeOffset(2026, 2, 28, 12, 0, 0, TimeSpan.Zero));
            var alertEngine = new AlertEngineService(session, time);
            var activeFeb28 = await alertEngine.ReconcileAndDeliverAsync(deliverExternal: false);
            var leapAlert = activeFeb28.FirstOrDefault(a => a.SourceEntityId == leapPersonId);
            Assert.IsNotNull(leapAlert);
            Assert.AreEqual(new DateOnly(2026, 2, 28), leapAlert.OccurrenceDate);

            // Dismiss for this year
            await alertEngine.DismissForOccurrenceAsync(leapAlert.Id);
            var afterDismiss = await alertEngine.ReconcileAndDeliverAsync(deliverExternal: false);
            Assert.IsFalse(afterDismiss.Any(a => a.SourceEntityId == leapPersonId));

            // Advance to Monday 2026-03-02: Sunday 03-01 must still show as "Ontem" in Today snapshot
            time.SetUtcNow(new DateTimeOffset(2026, 3, 2, 12, 0, 0, TimeSpan.Zero));
            await alertEngine.ReconcileAndDeliverAsync(deliverExternal: false);
            var todayService = new TodayQueryService(session, time);
            var snapshot = await todayService.BuildSnapshotAsync();
            var sundayCard = snapshot.Birthdays.FirstOrDefault(b => b.PersonId == sundayPersonId);
            Assert.IsNotNull(sundayCard);
            Assert.IsTrue(sundayCard.IsYesterday);
            Assert.AreEqual("Ontem", sundayCard.RelativeBadge);

            // Purge operational history older than 7 days preserves dismissed alert marker
            time.AdvanceDays(8);
            var purged = await alertEngine.PurgeOperationalHistoryAsync();
            Assert.IsGreaterThan(0, purged);

            // Next year (2027), leap birthday alerts again on Feb 28
            time.SetUtcNow(new DateTimeOffset(2027, 2, 28, 12, 0, 0, TimeSpan.Zero));
            var nextYearAlerts = await alertEngine.ReconcileAndDeliverAsync(deliverExternal: false);
            Assert.IsTrue(nextYearAlerts.Any(a => a.SourceEntityId == leapPersonId && a.OccurrenceDate == new DateOnly(2027, 2, 28)));
        }
        finally
        {
            Cleanup(session, paths);
        }
    }
}
