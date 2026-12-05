using System.Text.Json;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.People;

public enum ImportMatchCategory
{
    NewPerson = 0,
    ExistingLink = 1,
    SuggestedMatch = 2,
    RequiresReview = 3,
    SkippedByPriorDecision = 4
}

public sealed record ImportCandidateEvaluation(
    ImportedContactCandidate Candidate,
    ImportMatchCategory Category,
    IReadOnlyList<Guid> MatchedPersonIds,
    string Reason);

public sealed record ImportPreviewSummary(
    string FormatName,
    IReadOnlyList<string> RecognizedFields,
    IReadOnlyList<string> IncompatibleSections,
    int NewCount,
    int ExistingLinkCount,
    int PossibleDuplicateCount,
    IReadOnlyList<ImportCandidateEvaluation> Evaluations);

public sealed class ContactImportService(
    IVaultSession vaultSession,
    TimeProvider timeProvider,
    IContextService? contexts = null,
    AccountOperationCoordinator? operationCoordinator = null,
    RecordMutationCoordinator? mutationCoordinator = null)
{
    private readonly AccountOperationCoordinator _operationCoordinator = operationCoordinator ?? new AccountOperationCoordinator();
    private readonly RecordMutationCoordinator _mutationCoordinator = mutationCoordinator ?? new RecordMutationCoordinator();
    private OwnerContext Scope => contexts?.CurrentContext ?? OwnerContext.Local;
    public async Task<ImportPreviewSummary> EvaluateImportAsync(
        string formatName,
        IReadOnlyList<string> recognizedFields,
        IReadOnlyList<string> incompatibleSections,
        IReadOnlyList<ImportedContactCandidate> candidates,
        CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var people = await db.People.InContext(Scope)
            .Include(p => p.Phones)
            .Include(p => p.Emails)
            .Include(p => p.Provenances)
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var decisions = await db.ImportDecisions.InContext(Scope)
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var evaluations = new List<ImportCandidateEvaluation>(candidates.Count);
        var newCount = 0;
        var existingCount = 0;
        var dupCount = 0;

        foreach (var c in candidates)
        {
            var linkedPerson = people.FirstOrDefault(p => p.Provenances.Any(pr =>
                pr.SourceKind == c.SourceKind &&
                pr.ExternalAccountId == c.ExternalAccountId &&
                pr.ExternalRecordId == c.ExternalRecordId));

            if (linkedPerson is not null)
            {
                existingCount++;
                evaluations.Add(new ImportCandidateEvaluation(
                    c, ImportMatchCategory.ExistingLink, [linkedPerson.Id], MeridianDesk.Core.Resources.Strings.Import_ExternalLinkExists));
                continue;
            }

            var priorKeepSeparate = decisions.Any(d =>
                d.SourceKind == c.SourceKind &&
                d.ExternalAccountId == c.ExternalAccountId &&
                d.ExternalKey == c.ExternalRecordId &&
                d.DecisionKind == ImportDecisionKind.KeepSeparate);

            if (priorKeepSeparate)
            {
                evaluations.Add(new ImportCandidateEvaluation(
                    c, ImportMatchCategory.SkippedByPriorDecision, [], MeridianDesk.Core.Resources.Strings.Import_MarkedKeepSeparate));
                continue;
            }

            var emailSet = c.Emails.Select(e => PhoneNormalizer.NormalizeEmail(e.Email)).ToHashSet();
            var phoneSet = c.Phones
                .Select(p => PhoneNormalizer.ExtractDigits(PhoneNormalizer.Normalize(p.Number).NormalizedE164 ?? p.Number))
                .Where(d => d.Length >= 8)
                .ToHashSet();

            var byEmailOrPhone = people.Where(p =>
                p.Emails.Any(e => emailSet.Contains(e.NormalizedEmail)) ||
                p.Phones.Any(ph =>
                {
                    var d = PhoneNormalizer.ExtractDigits(ph.NormalizedE164 ?? ph.RawNumber);
                    return d.Length >= 8 && phoneSet.Contains(d);
                })).Select(p => p.Id).Distinct().ToList();

            if (byEmailOrPhone.Count == 1)
            {
                dupCount++;
                evaluations.Add(new ImportCandidateEvaluation(
                    c, ImportMatchCategory.SuggestedMatch, byEmailOrPhone, MeridianDesk.Core.Resources.Strings.Import_EmailOrPhoneMatches));
                continue;
            }

            if (byEmailOrPhone.Count > 1)
            {
                dupCount++;
                evaluations.Add(new ImportCandidateEvaluation(
                    c, ImportMatchCategory.RequiresReview, byEmailOrPhone, MeridianDesk.Core.Resources.Strings.Import_SharedPhoneOrEmail));
                continue;
            }

            var normName = PhoneNormalizer.NormalizeNameForComparison(c.FullName);
            var byName = string.IsNullOrWhiteSpace(normName)
                ? []
                : people.Where(p => PhoneNormalizer.NormalizeNameForComparison(p.FullName) == normName)
                    .Select(p => p.Id)
                    .ToList();

            if (byName.Count > 0)
            {
                dupCount++;
                evaluations.Add(new ImportCandidateEvaluation(
                    c, ImportMatchCategory.RequiresReview, byName, MeridianDesk.Core.Resources.Strings.Import_SimilarNameFound));
                continue;
            }

            newCount++;
            evaluations.Add(new ImportCandidateEvaluation(
                c, ImportMatchCategory.NewPerson, [], MeridianDesk.Core.Resources.Strings.Import_NewContact));
        }

        return new ImportPreviewSummary(
            formatName,
            recognizedFields,
            incompatibleSections,
            newCount,
            existingCount,
            dupCount,
            evaluations);
    }

    public async Task<Guid> CreateNewFromCandidateAsync(
        ImportedContactCandidate candidate,
        CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();
        using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var ownerId = await ResolveImportOwnerAsync(db, candidate, cancellationToken);
        var person = BuildNewPerson(candidate, now, ownerId);
        db.People.Add(person);

        db.ImportDecisions.Add(new ImportDecision
        {
            OwnerAccountId = ownerId,
            SourceKind = candidate.SourceKind,
            ExternalAccountId = candidate.ExternalAccountId,
            ExternalKey = candidate.ExternalRecordId,
            TargetPersonId = person.Id,
            DecisionKind = ImportDecisionKind.Merged,
            DecidedAtUtc = now
        });

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return person.Id;
    }

    public async Task MergeIntoExistingAsync(
        Guid localPersonId,
        ImportedContactCandidate candidate,
        ContactMergeRequest mergeRequest,
        CancellationToken cancellationToken = default)
    {
        await using var mutation = await AcquirePersonMutationAsync(localPersonId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();
        using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var person = await db.People.InContext(Scope)
            .Include(p => p.Phones)
            .Include(p => p.Emails)
            .Include(p => p.Addresses)
            .Include(p => p.SocialProfiles)
            .Include(p => p.Provenances)
            .FirstOrDefaultAsync(p => p.Id == localPersonId, cancellationToken)
            ?? throw new UserSafeException(MeridianDesk.Core.Resources.Strings.Import_LocalContactNotFound);

        var candidateOwnerId = await ResolveImportOwnerAsync(db, candidate, cancellationToken);
        if (candidateOwnerId != person.OwnerAccountId)
            throw new UserSafeException(MeridianDesk.Core.Resources.Strings.Import_DifferentOwnersMergeBlocked);

        ContactMergeRules.ApplyMerge(person, candidate, mergeRequest, now);

        var existingDecision = await db.ImportDecisions.InContext(Scope).FirstOrDefaultAsync(d =>
            d.SourceKind == candidate.SourceKind &&
            d.ExternalAccountId == candidate.ExternalAccountId &&
            d.ExternalKey == candidate.ExternalRecordId, cancellationToken);

        if (existingDecision is null)
        {
            db.ImportDecisions.Add(new ImportDecision
            {
                OwnerAccountId = person.OwnerAccountId,
                SourceKind = candidate.SourceKind,
                ExternalAccountId = candidate.ExternalAccountId,
                ExternalKey = candidate.ExternalRecordId,
                TargetPersonId = person.Id,
                DecisionKind = ImportDecisionKind.Merged,
                DecidedAtUtc = now
            });
        }
        else
        {
            existingDecision.TargetPersonId = person.Id;
            existingDecision.DecisionKind = ImportDecisionKind.Merged;
            existingDecision.DecidedAtUtc = now;
        }

        if (mergeRequest.QueuePushToGoogle)
        {
            var googleProv = person.Provenances.FirstOrDefault(p => p.SourceKind == ContactSourceKind.GooglePeople);
            if (googleProv is not null && Guid.TryParse(googleProv.ExternalAccountId, out var accountGuid))
            {
                db.SyncOutboxItems.Add(new SyncOutboxItem
                {
                    ConnectedAccountId = accountGuid,
                    OperationKind = OutboxOperationKind.UpsertContact,
                    EntityType = nameof(Person),
                    EntityId = person.Id,
                    ClientCorrelationId = $"person-merge:{person.Id:N}:{now.ToUnixTimeMilliseconds()}",
                    PayloadJson = JsonSerializer.Serialize(new { PersonId = person.Id, ExternalRecordId = googleProv.ExternalRecordId }),
                    Status = OutboxStatus.Pending,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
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
            var accounts = await _operationCoordinator.AcquireAsync(expectedAccounts, cancellationToken);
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
        throw new UserSafeException(MeridianDesk.Core.Resources.Strings.Import_ContactOwnerChanged);
    }

    private sealed class MutationLease(IAsyncDisposable accounts, IAsyncDisposable record) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await record.DisposeAsync();
            await accounts.DisposeAsync();
        }
    }

    public async Task KeepSeparateAsync(
        ImportedContactCandidate candidate,
        CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();
        using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var ownerId = await ResolveImportOwnerAsync(db, candidate, cancellationToken);
        var person = BuildNewPerson(candidate, now, ownerId);
        db.People.Add(person);

        db.ImportDecisions.Add(new ImportDecision
        {
            OwnerAccountId = ownerId,
            SourceKind = candidate.SourceKind,
            ExternalAccountId = candidate.ExternalAccountId,
            ExternalKey = candidate.ExternalRecordId,
            TargetPersonId = person.Id,
            DecisionKind = ImportDecisionKind.KeepSeparate,
            DecidedAtUtc = now
        });

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    private async Task<Guid?> ResolveImportOwnerAsync(MeridianDeskDbContext db, ImportedContactCandidate candidate, CancellationToken cancellationToken)
    {
        if (contexts?.CurrentContext.Kind == OwnerContextKind.Unavailable)
            throw new UserSafeException(MeridianDesk.Core.Resources.Strings.Import_NoContextForImport);

        if (candidate.SourceKind == ContactSourceKind.GooglePeople)
        {
            if (Guid.TryParse(candidate.ExternalAccountId, out var localAccountId) &&
                await db.ConnectedAccounts.AnyAsync(a => a.Id == localAccountId, cancellationToken))
                return ValidateImportOwnerInContext(localAccountId);
            var owner = await db.ConnectedAccounts.AsNoTracking()
                .Where(a => a.ExternalAccountId == candidate.ExternalAccountId)
                .Select(a => (Guid?)a.Id).FirstOrDefaultAsync(cancellationToken);
            if (owner is not null)
                return ValidateImportOwnerInContext(owner.Value);
        }
        return contexts is null ? null : await contexts.GetCreationOwnerAsync(cancellationToken: cancellationToken);
    }

    private Guid ValidateImportOwnerInContext(Guid sourceOwnerId)
    {
        var scope = contexts!.CurrentContext;
        if (scope.Kind == OwnerContextKind.Account && scope.AccountId != sourceOwnerId)
            throw new UserSafeException(MeridianDesk.Core.Resources.Strings.Import_ContactBelongsToOtherGoogleAccount);
        if (scope.Kind == OwnerContextKind.Local)
            throw new UserSafeException(MeridianDesk.Core.Resources.Strings.Import_ContactBelongsToGoogleAccount);
        return sourceOwnerId;
    }

    private static Person BuildNewPerson(ImportedContactCandidate c, DateTimeOffset now, Guid? ownerId)
    {
        var person = new Person
        {
            OwnerAccountId = ownerId,
            FullName = string.IsNullOrWhiteSpace(c.FullName) ? MeridianDesk.Core.Resources.Strings.Common_Unnamed : c.FullName.Trim(),
            Nickname = string.IsNullOrWhiteSpace(c.Nickname) ? null : c.Nickname.Trim(),
            BirthdayMonth = c.BirthdayMonth,
            BirthdayDay = c.BirthdayDay,
            BirthdayYear = c.BirthdayYear,
            Notes = string.IsNullOrWhiteSpace(c.Notes) ? null : c.Notes.Trim(),
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        foreach (var (num, label) in c.Phones)
        {
            var (norm, needsFix) = PhoneNormalizer.Normalize(num);
            person.Phones.Add(new PersonPhone
            {
                PersonId = person.Id,
                RawNumber = num.Trim(),
                NormalizedE164 = norm,
                Label = string.IsNullOrWhiteSpace(label) ? MeridianDesk.Core.Resources.Strings.Core_DefaultPhoneMobile : label,
                NeedsRegionCorrection = needsFix
            });
        }

        foreach (var (email, label) in c.Emails)
        {
            person.Emails.Add(new PersonEmail
            {
                PersonId = person.Id,
                Email = email.Trim(),
                NormalizedEmail = PhoneNormalizer.NormalizeEmail(email),
                Label = string.IsNullOrWhiteSpace(label) ? MeridianDesk.Core.Resources.Strings.Core_DefaultEmailPersonal : label
            });
        }

        foreach (var (addr, label) in c.Addresses)
        {
            person.Addresses.Add(new PersonAddress
            {
                PersonId = person.Id,
                AddressText = addr.Trim(),
                Label = string.IsNullOrWhiteSpace(label) ? MeridianDesk.Core.Resources.Strings.Core_DefaultAddressHome : label
            });
        }

        foreach (var (platform, handle, extId) in c.SocialProfiles)
        {
            person.SocialProfiles.Add(new PersonSocialProfile
            {
                PersonId = person.Id,
                Platform = platform,
                HandleOrUrl = handle.Trim(),
                ExternalId = extId
            });
        }

        person.Provenances.Add(new PersonProvenance
        {
            PersonId = person.Id,
            SourceKind = c.SourceKind,
            ExternalAccountId = c.ExternalAccountId,
            ExternalRecordId = c.ExternalRecordId,
            RemoteETag = c.ETag,
            SyncState = SyncState.Synced,
            LastSyncedAtUtc = now
        });

        return person;
    }
}
