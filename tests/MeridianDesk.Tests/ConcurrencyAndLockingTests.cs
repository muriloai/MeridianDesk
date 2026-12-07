using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Settings;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Notes;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Infrastructure.Vault;
using MeridianDesk.Integrations.Google;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class ConcurrencyAndLockingTests
{
    private static async Task<(string Root, VaultSessionService Session)> CreateVaultAsync(string prefix)
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_conc_{prefix}_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var session = new VaultSessionService(TimeProvider.System, paths);
        var created = await session.CreateVaultAsync("SenhaTeste123", Argon2Parameters.FastForTests);
        Assert.IsTrue(created.IsSuccess, created.ErrorMessage);
        return (root, session);
    }

    private static ConnectedAccount CreateAccount(Guid id, string externalId, string email) => new()
    {
        Id = id,
        ExternalAccountId = externalId,
        Email = email,
        DisplayName = externalId,
        EncryptedAccessToken = "tok",
        EncryptedRefreshToken = "ref",
        TokenExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1)
    };

    private static async Task CleanupVaultAsync(string root, VaultSessionService session)
    {
        session.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(root))
        {
            for (var i = 0; i < 10; i++)
            {
                try { Directory.Delete(root, recursive: true); break; }
                catch (IOException) when (i < 9) { await Task.Delay(50); }
            }
        }
    }

    [TestMethod]
    public async Task NotesService_UpdateNote_WhenVerificationFails_ReleasesBothAccountAndRecordLocks()
    {
        var (root, session) = await CreateVaultAsync("note_fail");
        try
        {
            var accountId = Guid.NewGuid();
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.Add(CreateAccount(accountId, "ext-note-fail", "note-fail@example.com"));
                await db.SaveChangesAsync();
            }

            var contexts = new ContextService(session);
            await contexts.InitializeAsync();
            await contexts.SetCurrentAsync(OwnerContext.ForAccount(accountId));

            var locks = new SessionLockCoordinators();
            var faultSession = new FaultOnNthCreateDbContextSession(session);
            var notes = new NotesService(faultSession, TimeProvider.System, contexts, locks.Accounts, locks.Records);

            var created = await notes.CreateNoteAsync("Título", "Inicial");

            // Arm fault on the 2nd CreateDbContext() call (verification step after acquiring account + record locks).
            faultSession.ArmFaultAtCall(2, () => new InvalidOperationException("Simulated verify read failure"));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                notes.UpdateNoteAsync(created.Id, "Falha", "Não persistido"));

            // Both locks must be released: account lock acquires promptly and subsequent edit succeeds within bounded time.
            await using (await locks.Accounts.AcquireAsync([accountId]).WaitAsync(TimeSpan.FromSeconds(2)))
            {
            }
            await notes.UpdateNoteAsync(created.Id, "Atualizado", "Persistido após falha")
                .WaitAsync(TimeSpan.FromSeconds(2));

            await using var checkDb = session.CreateDbContext();
            var saved = await checkDb.Notes.SingleAsync(n => n.Id == created.Id);
            Assert.AreEqual("Atualizado", saved.Title);
            Assert.AreEqual("Persistido após falha", saved.Body);
        }
        finally
        {
            await CleanupVaultAsync(root, session);
        }
    }

    [TestMethod]
    public async Task NotesService_UpdateNote_WhenCancelledDuringVerification_ReleasesBothAccountAndRecordLocks()
    {
        var (root, session) = await CreateVaultAsync("note_cancel");
        try
        {
            var accountId = Guid.NewGuid();
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.Add(CreateAccount(accountId, "ext-note-cancel", "note-cancel@example.com"));
                await db.SaveChangesAsync();
            }

            var contexts = new ContextService(session);
            await contexts.InitializeAsync();
            await contexts.SetCurrentAsync(OwnerContext.ForAccount(accountId));

            var locks = new SessionLockCoordinators();
            var faultSession = new FaultOnNthCreateDbContextSession(session);
            var notes = new NotesService(faultSession, TimeProvider.System, contexts, locks.Accounts, locks.Records);
            var created = await notes.CreateNoteAsync("Nota", "Corpo");

            using var cts = new CancellationTokenSource();
            faultSession.ArmFaultAtCall(2, () =>
            {
                cts.Cancel();
                return new OperationCanceledException(cts.Token);
            });

            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                notes.UpdateNoteAsync(created.Id, "Cancelada", "X", cancellationToken: cts.Token));

            await using (await locks.Accounts.AcquireAsync([accountId]).WaitAsync(TimeSpan.FromSeconds(2)))
            {
            }
            await notes.UpdateNoteAsync(created.Id, "Nota Final", "Liberada")
                .WaitAsync(TimeSpan.FromSeconds(2));

            await using var checkDb = session.CreateDbContext();
            var saved = await checkDb.Notes.SingleAsync(n => n.Id == created.Id);
            Assert.AreEqual("Nota Final", saved.Title);
        }
        finally
        {
            await CleanupVaultAsync(root, session);
        }
    }

    [TestMethod]
    public async Task NotesService_DeleteGroup_WhenVerificationFails_ReleasesBothAccountAndRecordLocks()
    {
        var (root, session) = await CreateVaultAsync("group_fail");
        try
        {
            var accountId = Guid.NewGuid();
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.Add(CreateAccount(accountId, "ext-grp-fail", "grp-fail@example.com"));
                await db.SaveChangesAsync();
            }

            var contexts = new ContextService(session);
            await contexts.InitializeAsync();
            await contexts.SetCurrentAsync(OwnerContext.ForAccount(accountId));

            var locks = new SessionLockCoordinators();
            var faultSession = new FaultOnNthCreateDbContextSession(session);
            var notes = new NotesService(faultSession, TimeProvider.System, contexts, locks.Accounts, locks.Records);
            var group = await notes.CreateGroupAsync("Grupo Teste");

            faultSession.ArmFaultAtCall(2, () => new InvalidOperationException("Simulated group verify failure"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => notes.DeleteGroupAsync(group.Id));

            await using (await locks.Accounts.AcquireAsync([accountId]).WaitAsync(TimeSpan.FromSeconds(2)))
            {
            }
            var deleted = await notes.DeleteGroupAsync(group.Id).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.IsTrue(deleted.IsSuccess);
        }
        finally
        {
            await CleanupVaultAsync(root, session);
        }
    }

    [TestMethod]
    public async Task AccountOperationCoordinator_IsInstanceScoped_And_ReleasesAcquiredLocksOnCancellation()
    {
        var sharedAccountId = Guid.NewGuid();
        var secondAccountId = Guid.NewGuid();
        var coord1 = new AccountOperationCoordinator();
        var coord2 = new AccountOperationCoordinator();

        await using var lease1 = await coord1.AcquireAsync([sharedAccountId]);
        // Separate coordinator instances represent isolated sessions and must not block each other.
        await using (await coord2.AcquireAsync([sharedAccountId]).WaitAsync(TimeSpan.FromSeconds(1)))
        {
        }

        // Acquire secondId in sorted order, then request [secondId, firstId] with cancellation:
        // firstId is acquired first and must be released cleanly when waiting on secondId is cancelled.
        var ordered = new[] { sharedAccountId, secondAccountId }.OrderBy(id => id).ToArray();
        var firstId = ordered[0];
        var secondId = ordered[1];

        await lease1.DisposeAsync();
        await using var heldSecond = await coord1.AcquireAsync([secondId]);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            coord1.AcquireAsync([secondId, firstId], cts.Token));

        // firstId MUST NOT remain locked after partial acquisition failed/cancelled on secondId.
        await using (await coord1.AcquireAsync([firstId]).WaitAsync(TimeSpan.FromSeconds(1)))
        {
        }
    }

    [TestMethod]
    public async Task NotesAndTransfer_ConcurrentEditAndTransferOnSameNote_AreSerialized_WhileDifferentRecordsRunInParallel()
    {
        var (root, session) = await CreateVaultAsync("edit_transfer");
        try
        {
            var sourceAccId = Guid.NewGuid();
            var destAccId = Guid.NewGuid();
            var otherAccId = Guid.NewGuid();
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.AddRange(
                    CreateAccount(sourceAccId, "src-ext", "src@example.com"),
                    CreateAccount(destAccId, "dst-ext", "dst@example.com"),
                    CreateAccount(otherAccId, "oth-ext", "oth@example.com"));
                await db.SaveChangesAsync();
            }

            var contexts = new ContextService(session);
            await contexts.InitializeAsync();
            await contexts.SetCurrentAsync(OwnerContext.All);

            var locks = new SessionLockCoordinators();
            var notes = new NotesService(session, TimeProvider.System, contexts, locks.Accounts, locks.Records);

            var noteA = await notes.CreateNoteAsync("Nota A", "Original A", ownerSelection: OwnerSelection.ForAccount(sourceAccId));
            var noteB = await notes.CreateNoteAsync("Nota B", "Original B", ownerSelection: OwnerSelection.ForAccount(otherAccId));
            var destGroup = await notes.CreateGroupAsync("Destino A", ownerSelection: OwnerSelection.ForAccount(destAccId));

            var enteredApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var transferPort = new BlockingNoteTransferPort(enteredApply, releaseApply);
            var diagLog = new TransferDiagnosticLog(Path.Combine(root, "transfer.log"));
            var transferService = new GoogleRecordTransferService(
                session, transferPort, TimeProvider.System, locks.Accounts, diagLog, locks.Records);

            var transferTask = transferService.StartOnlineAsync(
                TransferRecordKind.Note, noteA.Id, destAccId, destGroup.Id);

            await enteredApply.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Concurrent edit on Note A (same record/owner) must wait while transfer holds locks;
            // edit on Note B (different owner & record) must complete immediately in parallel!
            var editNoteATask = notes.UpdateNoteAsync(noteA.Id, "Nota A", "Editada após transferência");
            await notes.UpdateNoteAsync(noteB.Id, "Nota B", "Editada em paralelo")
                .WaitAsync(TimeSpan.FromSeconds(2));

            await Task.Delay(60);
            Assert.IsFalse(editNoteATask.IsCompleted, "Edit on Note A must wait while transfer holds shared locks.");

            releaseApply.TrySetResult();
            var transferResult = await transferTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(transferResult.Succeeded, transferResult.Message);

            await editNoteATask.WaitAsync(TimeSpan.FromSeconds(5));

            await using var verify = session.CreateDbContext();
            var savedA = await verify.Notes.SingleAsync(n => n.Id == noteA.Id);
            var savedB = await verify.Notes.SingleAsync(n => n.Id == noteB.Id);
            Assert.AreEqual(destAccId, savedA.OwnerAccountId);
            Assert.AreEqual("Editada após transferência", savedA.Body);
            Assert.AreEqual("Editada em paralelo", savedB.Body);
        }
        finally
        {
            await CleanupVaultAsync(root, session);
        }
    }

    private sealed class BlockingNoteTransferPort(
        TaskCompletionSource enteredApply,
        TaskCompletionSource releaseApply) : IGoogleRecordTransferPort
    {
        public Task<GoogleTransferValidation> ReceiveAndValidateAsync(
            RecordTransferOperation operation, string originalRecordJson, string destinationRecordJson,
            bool proceedDespitePossibleDuplicate, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GoogleTransferValidation(true, false, false, null));

        public async Task<GoogleTransferApplyResult> ApplyDestinationAsync(
            RecordTransferOperation operation, string destinationRecordJson, CancellationToken cancellationToken = default)
        {
            enteredApply.TrySetResult();
            await releaseApply.Task.WaitAsync(cancellationToken);
            return new GoogleTransferApplyResult($"remote-{operation.Id:N}", "etag-1");
        }

        public Task DeleteOriginAsync(RecordTransferOperation operation, string originalRecordJson, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task RollbackDestinationAsync(RecordTransferOperation operation, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FaultOnNthCreateDbContextSession(IVaultSession inner) : IVaultSession
    {
        private int _armedCallNumber = -1;
        private int _callCount;
        private Func<Exception>? _faultFactory;

        public void ArmFaultAtCall(int callNumber, Func<Exception> faultFactory)
        {
            _callCount = 0;
            _armedCallNumber = callNumber;
            _faultFactory = faultFactory;
        }

        public VaultPaths Paths => inner.Paths;
        public bool IsVaultOpened => inner.IsVaultOpened;
        public bool IsUiLocked => inner.IsUiLocked;
        public bool HasUnlockedOnce => inner.HasUnlockedOnce;
        public VaultMetadata? CurrentMetadata => inner.CurrentMetadata;
        public event EventHandler? StateChanged
        {
            add => inner.StateChanged += value;
            remove => inner.StateChanged -= value;
        }

        public MeridianDeskDbContext CreateDbContext()
        {
            if (_armedCallNumber > 0 && Interlocked.Increment(ref _callCount) == _armedCallNumber)
            {
                _armedCallNumber = -1;
                var ex = _faultFactory?.Invoke() ?? new InvalidOperationException("Injected fault");
                throw ex;
            }
            return inner.CreateDbContext();
        }

        public string ProtectSecret(string plaintext, string purpose) => inner.ProtectSecret(plaintext, purpose);
        public string? UnprotectSecret(string? protectedValue, string purpose) => inner.UnprotectSecret(protectedValue, purpose);
        public void UpdatePaths(VaultPaths newPaths) => inner.UpdatePaths(newPaths);
        public Task<Result<string>> CreateVaultAsync(string password, Argon2Parameters? kdfOverride = null, CancellationToken cancellationToken = default) =>
            inner.CreateVaultAsync(password, kdfOverride, cancellationToken);
        public Task<Result<string>> CreateVaultAsync(string password, string? vaultName = null, Argon2Parameters? kdfOverride = null, string? uiLanguage = null, string? currencyCode = null, string? defaultPhoneCountryCode = null, CancellationToken cancellationToken = default) =>
            inner.CreateVaultAsync(password, vaultName, kdfOverride, uiLanguage, currencyCode, defaultPhoneCountryCode, cancellationToken);
        public Task<IReadOnlyList<VaultSchemaHistoryEntry>> GetSchemaHistoryAsync(CancellationToken cancellationToken = default) =>
            inner.GetSchemaHistoryAsync(cancellationToken);
        public Task<Result> UnlockWithPasswordAsync(string password, CancellationToken cancellationToken = default) =>
            inner.UnlockWithPasswordAsync(password, cancellationToken);
        public Task<Result> UnlockWithRecoveryKeyAsync(string recoveryKey, string newPassword, Argon2Parameters? kdfOverride = null, CancellationToken cancellationToken = default) =>
            inner.UnlockWithRecoveryKeyAsync(recoveryKey, newPassword, kdfOverride, cancellationToken);
        public Task<Result> ChangePasswordAsync(string currentPassword, string newPassword, Argon2Parameters? kdfOverride = null, CancellationToken cancellationToken = default) =>
            inner.ChangePasswordAsync(currentPassword, newPassword, kdfOverride, cancellationToken);
        public void LockUi() => inner.LockUi();
        public Task<Result> UnlockUiWithPasswordAsync(string password, CancellationToken cancellationToken = default) =>
            inner.UnlockUiWithPasswordAsync(password, cancellationToken);
        public Task<Result<string>> CreateEncryptedBackupAsync(string? destinationDirectory = null, CancellationToken cancellationToken = default) =>
            inner.CreateEncryptedBackupAsync(destinationDirectory, cancellationToken);
        public Task<Result> RestoreBackupAsync(string backupZipPath, VaultPaths targetPaths, CancellationToken cancellationToken = default) =>
            inner.RestoreBackupAsync(backupZipPath, targetPaths, cancellationToken);
        public void CloseVault() => inner.CloseVault();
        public void Dispose() => inner.Dispose();
    }
}
