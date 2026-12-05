using MeridianDesk.Core.People;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Focus;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Tests;

internal sealed class FocusClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    private long _timestamp;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _timestamp;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan duration) { _now += duration; _timestamp += duration.Ticks; }
}

[TestClass]
public sealed class FocusDockTests
{
    private static async Task<(VaultSessionService Session, VaultPaths Paths, FocusClock Clock, FocusDockService Focus)> CreateAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_focus_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var clock = new FocusClock(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var session = new VaultSessionService(clock, paths);
        var created = await session.CreateVaultAsync("SenhaFoco123", Argon2Parameters.FastForTests);
        Assert.IsTrue(created.IsSuccess, created.ErrorMessage);
        var focus = new FocusDockService(session, clock);
        await focus.ActivateAsync();
        return (session, paths, clock, focus);
    }

    private static void Cleanup(VaultSessionService session, VaultPaths paths, FocusDockService focus)
    {
        focus.Dispose();
        session.Dispose();
        var root = Directory.GetParent(paths.DataDirectory)!.FullName;
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    private static async Task UnlockEditingAsync(FocusDockService focus) =>
        Assert.IsTrue(await focus.UnlockEditingAsync("SenhaFoco123"));

    [TestMethod]
    public async Task QueueInterruptionsAndTimeStayLocalAndPersisted()
    {
        var (session, paths, clock, focus) = await CreateAsync();
        try
        {
            await UnlockEditingAsync(focus);
            var a = await focus.CreateTaskAsync("A");
            var b = await focus.CreateTaskAsync("B");
            var c = await focus.CreateTaskAsync("C");
            await focus.MoveAsync(c, -1);
            Assert.HasCount(3, (await focus.ReadAsync()).Queue);
            Assert.AreEqual(c, (await focus.ReadAsync()).Queue[1].Id);
            await focus.MoveAsync(c, 1);

            await focus.StartAsync(a);
            clock.Advance(TimeSpan.FromMinutes(5));
            await focus.StartAsync(b);
            clock.Advance(TimeSpan.FromMinutes(3));
            await focus.StartAsync(c);
            clock.Advance(TimeSpan.FromMinutes(2));
            await UnlockEditingAsync(focus);
            await focus.CompleteAsync(c);
            var afterC = await focus.ReadAsync();
            Assert.IsFalse(afterC.IsRunning);
            Assert.AreEqual(b, afterC.ResumeTaskId);
            Assert.AreEqual(TimeSpan.FromMinutes(5), afterC.Queue.Single(t => t.Id == a).Elapsed);
            Assert.AreEqual(TimeSpan.FromMinutes(3), afterC.Queue.Single(t => t.Id == b).Elapsed);

            await focus.ResumeAsync();
            await focus.ResumeAsync(); // repeat cannot restart the clock
            clock.Advance(TimeSpan.FromMinutes(1));
            await UnlockEditingAsync(focus);
            await focus.CompleteAsync(b);
            Assert.AreEqual(a, (await focus.ReadAsync()).ResumeTaskId);
            await focus.ResumeAsync();
            clock.Advance(TimeSpan.FromMinutes(1));
            await focus.PauseAsync();
            var final = await focus.ReadAsync();
            Assert.AreEqual(TimeSpan.FromMinutes(6), final.Queue.Single().Elapsed);

            using var db = session.CreateDbContext();
            Assert.IsTrue((await db.TodoTasks.ToListAsync()).All(t => t.DueDate is null));
            Assert.IsTrue((await db.TodoTasks.ToListAsync()).All(t => t.SyncState == SyncState.Synced));
            await focus.CloseAsync();
            await focus.ActivateAsync();
            Assert.AreEqual(a, (await focus.ReadAsync()).Queue.Single().Id);
        }
        finally { Cleanup(session, paths, focus); }
    }

    [TestMethod]
    public async Task CrashRecoversOnlyCheckpointAndUiLockDoesNotPause()
    {
        var (session, paths, clock, focus) = await CreateAsync();
        FocusDockService? restarted = null;
        try
        {
            await UnlockEditingAsync(focus);
            var id = await focus.CreateTaskAsync("Concentração");
            await focus.StartAsync(id);
            clock.Advance(TimeSpan.FromSeconds(15));
            await focus.CheckpointAsync();
            session.LockUi();
            clock.Advance(TimeSpan.FromSeconds(10));
            Assert.IsTrue((await focus.ReadAsync()).IsRunning);
            await Assert.ThrowsAsync<InvalidOperationException>(() => focus.EditAsync(id, "Concentração", "Edição bloqueada"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => focus.CreateTaskAsync("Criação bloqueada"));
            await session.UnlockUiWithPasswordAsync("SenhaFoco123");
            await UnlockEditingAsync(focus);
            await focus.EditAsync(id, "Concentração", "Anotada após liberar as edições do dock");
            var another = await focus.CreateTaskAsync("Criada após liberar as edições do dock");
            Assert.IsTrue((await focus.ReadAsync()).Queue.Any(t => t.Id == another));
            focus.Revoke(); // simulates loss of the process without a final save

            restarted = new FocusDockService(session, clock);
            await restarted.ActivateAsync();
            var recovered = await restarted.ReadAsync();
            Assert.IsFalse(recovered.IsRunning);
            Assert.AreEqual(TimeSpan.FromSeconds(15), recovered.Queue.Single(t => t.Id == id).Elapsed);
        }
        finally
        {
            restarted?.Dispose();
            Cleanup(session, paths, focus);
        }
    }

    [TestMethod]
    public async Task CompletingRecurringOccurrenceUnpinsAndPreservesNextDate()
    {
        var (session, paths, clock, focus) = await CreateAsync();
        try
        {
            await UnlockEditingAsync(focus);
            var id = Guid.NewGuid();
            using (var db = session.CreateDbContext())
            {
                db.TodoTasks.Add(new TodoTask
                {
                    Id = id,
                    Title = "Revisão diária",
                    DueDate = new DateOnly(2026, 12, 3),
                    Recurrence = TaskRecurrenceKind.Daily,
                    UpdatedAtUtc = clock.GetUtcNow()
                });
                await db.SaveChangesAsync();
            }
            await focus.PinAsync(id);
            await focus.StartAsync(id);
            clock.Advance(TimeSpan.FromMinutes(2));
            await UnlockEditingAsync(focus);
            var next = await focus.CompleteAsync(id);
            Assert.AreEqual(new DateOnly(2026, 12, 4), next);
            Assert.IsEmpty((await focus.ReadAsync()).Queue);
            Assert.AreEqual(id, (await focus.ReadAsync()).UndoTaskId);
            await UnlockEditingAsync(focus);
            await focus.UndoLastCompletionAsync();
            Assert.AreEqual(id, (await focus.ReadAsync()).Queue.Single().Id);
            using (var restored = session.CreateDbContext())
            {
                Assert.AreEqual(new DateOnly(2026, 12, 3), (await restored.TodoTasks.SingleAsync(t => t.Id == id)).DueDate);
            }
            await focus.CompleteAsync(id);
            using var check = session.CreateDbContext();
            var task = await check.TodoTasks.SingleAsync(t => t.Id == id);
            Assert.IsFalse(task.IsCompleted);
            Assert.AreEqual(new DateOnly(2026, 12, 4), task.DueDate);
            Assert.AreEqual(TimeSpan.FromMinutes(2).Ticks, (await check.FocusTimeEntries.SingleAsync(e => e.TaskId == id)).ElapsedTicks);
        }
        finally { Cleanup(session, paths, focus); }
    }

    [TestMethod]
    public async Task SuspendExcludesSleepAndLocalFocusChangesDoNotChangeSyncState()
    {
        var (session, paths, clock, focus) = await CreateAsync();
        try
        {
            await UnlockEditingAsync(focus);
            var id = Guid.NewGuid();
            using (var db = session.CreateDbContext())
            {
                db.TodoTasks.Add(new TodoTask
                {
                    Id = id,
                    Title = "Com conflito",
                    ExternalTaskId = "remote-1",
                    SyncState = SyncState.NeedsAttention,
                    UpdatedAtUtc = clock.GetUtcNow()
                });
                await db.SaveChangesAsync();
            }
            await focus.PinAsync(id);
            await focus.StartAsync(id);
            clock.Advance(TimeSpan.FromMinutes(2));
            await focus.SuspendAsync();
            clock.Advance(TimeSpan.FromHours(1));
            Assert.IsFalse((await focus.ReadAsync()).IsRunning);
            Assert.AreEqual(TimeSpan.FromMinutes(2), (await focus.ReadAsync()).Queue.Single().Elapsed);
            await UnlockEditingAsync(focus);
            await focus.EditAsync(id, "Com conflito", "Anotação local");
            using var check = session.CreateDbContext();
            var task = await check.TodoTasks.SingleAsync(t => t.Id == id);
            Assert.AreEqual(SyncState.NeedsAttention, task.SyncState);
            Assert.AreEqual("Anotação local", task.Notes);
        }
        finally { Cleanup(session, paths, focus); }
    }

    [TestMethod]
    public async Task FreshVaultPersistsFocusCheckpointAndSegmentsAcrossReopen()
    {
        var (session, paths, clock, focus) = await CreateAsync();
        try
        {
            await UnlockEditingAsync(focus);
            var id = await focus.CreateTaskAsync("Preservar");
            await focus.StartAsync(id);
            clock.Advance(TimeSpan.FromSeconds(15));
            await focus.CheckpointAsync();
            focus.Revoke();
            session.CloseVault();
            var opened = await session.UnlockWithPasswordAsync("SenhaFoco123");
            Assert.IsTrue(opened.IsSuccess, opened.ErrorMessage);
            await focus.ActivateAsync();
            using var check = session.CreateDbContext();
            Assert.IsNotNull(await check.TodoTasks.SingleOrDefaultAsync(t => t.Id == id));
            Assert.AreEqual(TimeSpan.FromSeconds(15).Ticks, (await check.FocusTimeEntries.SingleAsync(t => t.TaskId == id)).ElapsedTicks);
            Assert.AreEqual(TimeSpan.FromSeconds(15).Ticks, (await check.FocusTimeSegments.SingleAsync(t => t.TaskId == id)).ElapsedTicks);
            Assert.IsFalse((await focus.ReadAsync()).IsRunning);
        }
        finally { Cleanup(session, paths, focus); }
    }

    [TestMethod]
    public async Task QuiescedOwnerRollbackPreservesDockAndCommittedRemovalDoesNotResurrectIt()
    {
        var (session, paths, clock, focus) = await CreateAsync();
        try
        {
            var account = new ConnectedAccount
            {
                Id = Guid.NewGuid(),
                ExternalAccountId = "offline-account",
                Email = "offline@example.test",
                DisplayName = "Conta offline",
                Status = AccountStatus.Revoked
            };
            using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.Add(account);
                await db.SaveChangesAsync();
            }

            await UnlockEditingAsync(focus);
            var completedId = await focus.CreateTaskAsync("Concluída", account.Id);
            var queuedId = await focus.CreateTaskAsync("Na fila", account.Id);
            var activeId = await focus.CreateTaskAsync("Ativa", account.Id);
            await focus.StartAsync(completedId);
            await focus.StartAsync(queuedId);
            await focus.StartAsync(activeId);
            clock.Advance(TimeSpan.FromMinutes(2));
            await UnlockEditingAsync(focus);
            await focus.CompleteAsync(completedId);

            var rollbackLease = await focus.QuiesceOwnerAsync(account.Id);
            try
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => focus.StartAsync(queuedId));
                using var db = session.CreateDbContext();
                await using var transaction = await db.Database.BeginTransactionAsync();
                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                {
                    await focus.ClearOwnerFromDockStateAsync(db, account.Id);
                    var tasks = await db.TodoTasks.Where(task => task.OwnerAccountId == account.Id).ToListAsync();
                    db.TodoTasks.RemoveRange(tasks);
                    db.ConnectedAccounts.Remove(await db.ConnectedAccounts.SingleAsync(item => item.Id == account.Id));
                    await db.SaveChangesAsync();
                    throw new InvalidOperationException("Falha de transação injetada.");
                });
                await transaction.RollbackAsync();
            }
            finally { await rollbackLease.DisposeAsync(); }

            var afterRollback = await focus.ReadAsync();
            Assert.IsTrue(afterRollback.Queue.Any(item => item.Id == queuedId));
            Assert.IsTrue(afterRollback.Queue.Any(item => item.Id == activeId));
            Assert.AreEqual(completedId, afterRollback.UndoTaskId);
            Assert.IsFalse(afterRollback.IsRunning);
            using (var db = session.CreateDbContext())
            {
                Assert.IsTrue(await db.ConnectedAccounts.AnyAsync(item => item.Id == account.Id));
                Assert.IsTrue(await db.TodoTasks.AnyAsync(task => task.Id == queuedId));
                var dock = await db.FocusDockStates.SingleAsync();
                Assert.AreEqual(activeId, dock.ActiveTaskId);
                Assert.AreEqual(queuedId, System.Text.Json.JsonSerializer.Deserialize<List<Guid>>(dock.ReturnStackJson)!.Single());
            }

            var committedLease = await focus.QuiesceOwnerAsync(account.Id);
            using (var db = session.CreateDbContext())
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                await focus.ClearOwnerFromDockStateAsync(db, account.Id);
                var tasks = await db.TodoTasks.Where(task => task.OwnerAccountId == account.Id).ToListAsync();
                var taskIds = tasks.Select(task => task.Id).ToHashSet();
                db.TodoTasks.RemoveRange(tasks);
                db.FocusTimeEntries.RemoveRange(await db.FocusTimeEntries.Where(entry => taskIds.Contains(entry.TaskId)).ToListAsync());
                db.FocusTimeSegments.RemoveRange(await db.FocusTimeSegments.Where(segment => segment.OwnerAccountId == account.Id).ToListAsync());
                db.ConnectedAccounts.Remove(await db.ConnectedAccounts.SingleAsync(item => item.Id == account.Id));
                await db.SaveChangesAsync();
                await transaction.CommitAsync();
            }
            committedLease.MarkCommitted();
            await committedLease.DisposeAsync();

            await focus.CheckpointAsync();
            var afterRemoval = await focus.ReadAsync();
            Assert.IsEmpty(afterRemoval.Queue);
            Assert.IsNull(afterRemoval.ActiveTaskId);
            Assert.IsNull(afterRemoval.UndoTaskId);
            using var finalDb = session.CreateDbContext();
            Assert.IsFalse(await finalDb.TodoTasks.AnyAsync(task => task.OwnerAccountId == account.Id));
            Assert.IsFalse(await finalDb.FocusTimeSegments.AnyAsync(segment => segment.OwnerAccountId == account.Id));
        }
        finally { Cleanup(session, paths, focus); }
    }
}
