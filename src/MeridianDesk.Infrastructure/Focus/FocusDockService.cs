using System.Text.Json;
using System.Security.Cryptography;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Focus;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Focus;

public sealed class FocusDockService(
    IVaultSession vault,
    TimeProvider clock,
    RecordMutationCoordinator? recordMutations = null,
    AccountOperationCoordinator? accountCoordinator = null) : IDisposable, IFocusOwnerRemovalGuard
{
    private readonly RecordMutationCoordinator _recordMutations = recordMutations ?? new RecordMutationCoordinator();
    private readonly AccountOperationCoordinator _accountCoordinator = accountCoordinator ?? new AccountOperationCoordinator();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<Guid> _quiescedOwnerIds = new();
    private readonly HashSet<Guid> _quiescedTaskIds = new();
    private CancellationTokenSource? _checkpointCancellation;
    private bool _authorized;
    private bool _editingUnlocked;
    private DateTimeOffset? _lastProtectedActivityUtc;
    private bool _subscribedVaultState;
    private string? _vaultPath;
    private long? _runningSince;
    private string? _lastError;
    private FocusUndo? _lastCompletion;

    private sealed record FocusUndo(
        Guid TaskId, string Title, DateOnly? DueDate, bool IsCompleted,
        DateTimeOffset? CompletedAtUtc, string? SubtasksJson, SyncState SyncState,
        DateTimeOffset CompletionAtUtc, FocusQueuePin Pin, int QueueIndex,
        Guid? PreviousActiveTaskId, Guid? PreviousResumeTaskId, string PreviousStackJson,
        Guid? ActiveAfter, Guid? ResumeAfter, string StackAfter);

    public event EventHandler? Changed;
    public event EventHandler? TasksChanged;
    public bool IsAuthorized => _authorized && vault.IsVaultOpened && vault.Paths.DatabasePath == _vaultPath;
    public bool IsEditingUnlocked => IsAuthorized && _editingUnlocked && !vault.IsUiLocked;

    public void LockEditing()
    {
        _editingUnlocked = false;
        _lastProtectedActivityUtc = null;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task<bool> UnlockEditingAsync(string password)
    {
        if (!IsAuthorized || vault.IsUiLocked || vault.CurrentMetadata is null)
            return false;
        var key = await Task.Run(() => VaultCrypto.TryUnprotectWithPassword(vault.CurrentMetadata, password));
        if (key is null)
            return false;
        CryptographicOperations.ZeroMemory(key);
        _editingUnlocked = true;
        _lastProtectedActivityUtc = clock.GetUtcNow();
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public async Task<IFocusOwnerRemovalLease> QuiesceOwnerAsync(Guid ownerAccountId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        HashSet<Guid>? taskIdSet = null;
        try
        {
            if (!vault.IsVaultOpened)
                throw new UserSafeException(Strings.Dock_VaultMustBeOpenToRemoveAccount);
            if (_quiescedOwnerIds.Contains(ownerAccountId))
                throw new UserSafeException(Strings.Dock_AccountRemovalInProgress);

            await using var db = vault.CreateDbContext();
            var taskListIds = await db.TaskListSources.AsNoTracking().Where(list => list.ConnectedAccountId == ownerAccountId)
                .Select(list => list.Id).ToListAsync(cancellationToken);
            var taskIds = await db.TodoTasks.AsNoTracking().Where(t => t.OwnerAccountId == ownerAccountId
                    || (t.TaskListSourceId.HasValue && taskListIds.Contains(t.TaskListSourceId.Value)))
                .Select(t => t.Id).ToListAsync(cancellationToken);
            taskIds.AddRange(await db.FocusTimeSegments.AsNoTracking()
                .Where(segment => segment.OwnerAccountId == ownerAccountId && segment.TaskId.HasValue)
                .Select(segment => segment.TaskId!.Value).ToListAsync(cancellationToken));
            taskIdSet = taskIds.ToHashSet();
            var state = await GetStateAsync(db);
            if (state.ActiveTaskId is Guid activeId && taskIdSet.Contains(activeId))
            {
                if (state.IsRunning && await db.TodoTasks.AnyAsync(t => t.Id == activeId, cancellationToken))
                    Checkpoint(db, state);
                EndActiveSegment(db, state);
                state.IsRunning = false;
                _runningSince = null;
            }
            await db.SaveChangesAsync(cancellationToken);
            _quiescedOwnerIds.Add(ownerAccountId);
            _quiescedTaskIds.UnionWith(taskIdSet);
            return new OwnerRemovalLease(this, ownerAccountId, taskIdSet!);
        }
        catch
        {
            _quiescedOwnerIds.Remove(ownerAccountId);
            if (taskIdSet is not null)
                _quiescedTaskIds.ExceptWith(taskIdSet);
            throw;
        }
        finally
        {
            _gate.Release();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task ClearOwnerFromDockStateAsync(
        MeridianDeskDbContext db,
        Guid ownerAccountId,
        CancellationToken cancellationToken = default)
    {
        if (!_quiescedOwnerIds.Contains(ownerAccountId))
            throw new UserSafeException(Strings.Dock_AccountMustBeQuiescent);

        var taskListIds = await db.TaskListSources.AsNoTracking()
            .Where(list => list.ConnectedAccountId == ownerAccountId)
            .Select(list => list.Id).ToListAsync(cancellationToken);
        var taskIds = await db.TodoTasks.AsNoTracking().Where(task => task.OwnerAccountId == ownerAccountId
                || (task.TaskListSourceId.HasValue && taskListIds.Contains(task.TaskListSourceId.Value)))
            .Select(task => task.Id).ToListAsync(cancellationToken);
        taskIds.AddRange(await db.FocusTimeSegments.AsNoTracking()
            .Where(segment => segment.OwnerAccountId == ownerAccountId && segment.TaskId.HasValue)
            .Select(segment => segment.TaskId!.Value).ToListAsync(cancellationToken));
        var removed = taskIds.ToHashSet();
        var state = await GetStateAsync(db);
        var queue = ParseQueue(state.QueueJson);
        queue.RemoveAll(pin => removed.Contains(pin.TaskId));
        state.QueueJson = JsonSerializer.Serialize(queue);
        var stack = ParseStack(state.ReturnStackJson);
        stack.RemoveAll(removed.Contains);
        state.ReturnStackJson = JsonSerializer.Serialize(stack);
        if (state.ActiveTaskId is Guid activeId && removed.Contains(activeId))
        {
            state.ActiveTaskId = null;
            state.ActiveSegmentId = null;
            state.IsRunning = false;
            _runningSince = null;
        }
        if (state.ResumeTaskId is Guid resumeId && removed.Contains(resumeId))
            state.ResumeTaskId = null;
        OfferPrevious(state, stack, queue);
        state.ReturnStackJson = JsonSerializer.Serialize(stack);
    }

    private async ValueTask ReleaseQuiescedOwnerAsync(Guid ownerAccountId, HashSet<Guid> taskIds, bool committed)
    {
        await _gate.WaitAsync();
        try
        {
            if (committed && _lastCompletion is { } completion && taskIds.Contains(completion.TaskId))
                _lastCompletion = null;
            _quiescedOwnerIds.Remove(ownerAccountId);
            _quiescedTaskIds.ExceptWith(taskIds);
        }
        finally
        {
            _gate.Release();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class OwnerRemovalLease(FocusDockService owner, Guid ownerAccountId, HashSet<Guid> taskIds) : IFocusOwnerRemovalLease
    {
        private int _disposed;
        private int _committed;
        public void MarkCommitted() => Interlocked.Exchange(ref _committed, 1);
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                await owner.ReleaseQuiescedOwnerAsync(ownerAccountId, taskIds, Volatile.Read(ref _committed) == 1);
        }
    }

    public async Task ActivateAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (!vault.IsVaultOpened || vault.IsUiLocked)
                throw new UserSafeException(Strings.Dock_UnlockVaultToOpen);
            if (_authorized && IsAuthorized)
                return;

            _vaultPath = vault.Paths.DatabasePath;
            if (!_subscribedVaultState)
            {
                vault.StateChanged += OnVaultStateChanged;
                _subscribedVaultState = true;
            }
            await using var db = vault.CreateDbContext();
            var state = await GetStateAsync(db);
            // A persisted running flag belongs to the previous process. The
            // checkpoint is final; the time while the app was down is excluded.
            var recoveredAfterCrash = state.IsRunning;
            if (recoveredAfterCrash)
            {
                state.IsRunning = false;
                if (state.ActiveSegmentId is Guid segmentId)
                {
                    var segment = await db.FocusTimeSegments.FirstOrDefaultAsync(s => s.Id == segmentId);
                    if (segment is not null)
                    { segment.EndedAtUtc ??= segment.UpdatedAtUtc; segment.UpdatedAtUtc = clock.GetUtcNow(); }
                    state.ActiveSegmentId = null;
                }
                await db.SaveChangesAsync();
            }
            _runningSince = null;
            _authorized = true;
            _editingUnlocked = false;
            _lastProtectedActivityUtc = null;
            _lastError = recoveredAfterCrash ? Strings.Dock_SessionRecoveredPaused : null;
            _lastCompletion = null;
            _checkpointCancellation = new CancellationTokenSource();
            _ = CheckpointLoopAsync(_checkpointCancellation.Token);
        }
        finally { _gate.Release(); }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task CloseAsync()
    {
        await _gate.WaitAsync();
        var runningBefore = _runningSince;
        try
        {
            if (!IsAuthorized)
                return;
            await using var db = vault.CreateDbContext();
            var state = await GetStateAsync(db);
            Checkpoint(db, state);
            EndActiveSegment(db, state);
            state.IsRunning = false;
            await db.SaveChangesAsync();
            _runningSince = null;
            _authorized = false;
            _editingUnlocked = false;
            _lastProtectedActivityUtc = null;
            _lastCompletion = null;
            _checkpointCancellation?.Cancel();
            _checkpointCancellation?.Dispose();
            _checkpointCancellation = null;
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException(nameof(FocusDockService), "CloseAsync", ex);
            _runningSince = runningBefore;
            _lastError = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_DockSaveTimeFailed, Strings.Error_Cancelled);
            throw;
        }
        finally
        {
            _gate.Release();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Revoke()
    {
        _authorized = false;
        _editingUnlocked = false;
        _lastProtectedActivityUtc = null;
        _vaultPath = null;
        _runningSince = null;
        _lastCompletion = null;
        _checkpointCancellation?.Cancel();
        _checkpointCancellation?.Dispose();
        _checkpointCancellation = null;
    }

    public Task<FocusDockSnapshot> ReadAsync() => RunAsync(async db =>
    {
        var state = await GetStateAsync(db);
        var queue = ParseQueue(state.QueueJson);
        if (await ReconcileAsync(db, state, queue))
            await db.SaveChangesAsync();
        var settings = await db.Settings.AsNoTracking().FirstOrDefaultAsync();
        var accounts = await db.ConnectedAccounts.AsNoTracking()
            .ToListAsync();
        var localEnabled = settings?.AllowLocalContext ?? true;
        var owners = new List<FocusOwnerChoice>();
        if (localEnabled)
            owners.Add(new FocusOwnerChoice(null, Strings.Common_Local));
        var ownerLabels = accounts.ToDictionary(a => a.Id,
            a => string.IsNullOrWhiteSpace(a.DisplayName) ? a.Email : a.DisplayName);
        owners.AddRange(ownerLabels.Select(pair => new FocusOwnerChoice(pair.Key, pair.Value)));
        bool IsValidOwner(Guid? ownerId) => ownerId is null ? localEnabled : ownerLabels.ContainsKey(ownerId.Value);
        string GetOwnerLabel(Guid? ownerId) => ownerId is null ? Strings.Common_Local : ownerLabels[ownerId.Value];
        if (!(settings?.AllowLocalContext ?? true))
        {
            var runningTask = state.ActiveTaskId is Guid activeId
                ? await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == activeId) : null;
            if (runningTask?.OwnerAccountId is null && state.IsRunning)
            {
                Checkpoint(db, state);
                state.IsRunning = false;
                EndActiveSegment(db, state);
                await db.SaveChangesAsync();
                _runningSince = null;
            }
        }
        var tasks = await db.TodoTasks.AsNoTracking().Where(t => !t.IsCompleted
            && (t.OwnerAccountId == null || accounts.Select(a => (Guid?)a.Id).Contains(t.OwnerAccountId)))
            .ToListAsync();
        if (!(settings?.AllowLocalContext ?? true))
            tasks.RemoveAll(t => t.OwnerAccountId is null);
        var byId = tasks.ToDictionary(t => t.Id);
        var elapsed = await db.FocusTimeEntries.AsNoTracking().ToDictionaryAsync(t => t.TaskId);
        var queued = new List<FocusDockItem>();
        foreach (var pin in queue)
        {
            if (!byId.TryGetValue(pin.TaskId, out var task))
                continue;
            var ticks = elapsed.GetValueOrDefault(task.Id)?.ElapsedTicks ?? 0;
            if (state.IsRunning && state.ActiveTaskId == task.Id && _runningSince is long start)
                ticks = AddTicks(ticks, clock.GetElapsedTime(start).Ticks);
            if (!IsValidOwner(task.OwnerAccountId))
                continue;
            queued.Add(new FocusDockItem(task.Id, task.Title, task.Notes, task.DueDate, TimeSpan.FromTicks(ticks), task.SyncState)
            { OwnerAccountId = task.OwnerAccountId, OwnerLabel = GetOwnerLabel(task.OwnerAccountId) });
        }
        var ids = queue.Select(p => p.TaskId).ToHashSet();
        var available = tasks.Where(t => !ids.Contains(t.Id)).OrderBy(t => t.Title)
            .Where(t => IsValidOwner(t.OwnerAccountId))
            .Select(t => new FocusDockItem(t.Id, t.Title, t.Notes, t.DueDate, TimeSpan.Zero, t.SyncState)
            { OwnerAccountId = t.OwnerAccountId, OwnerLabel = GetOwnerLabel(t.OwnerAccountId) }).ToList();
        var resumeTitle = state.ResumeTaskId is Guid resumeId && byId.TryGetValue(resumeId, out var resumeTask)
            ? resumeTask.Title : null;
        return new FocusDockSnapshot(queued, available, state.ActiveTaskId, state.ResumeTaskId,
            resumeTitle, state.IsRunning, _lastError, _lastCompletion?.TaskId, _lastCompletion?.Title)
        { Owners = owners, DefaultOwnerAccountId = settings?.DefaultOwnerAccountId };
    }, notify: false);

    public Task<Guid> CreateTaskAsync(string title) => CreateTaskCoreAsync(title, null, useDefault: true);

    public Task<Guid> CreateTaskAsync(string title, Guid? ownerAccountId) => CreateTaskCoreAsync(title, ownerAccountId, useDefault: false);

    private async Task<Guid> CreateTaskCoreAsync(string title, Guid? ownerAccountId, bool useDefault)
    {
        title = title.Trim();
        if (title.Length == 0)
            throw new UserSafeException(Strings.Dock_EnterTaskTitle);
        for (var attempt = 0; attempt < 6; attempt++)
        {
            if (!IsAuthorized)
                throw new UserSafeException(Strings.Dock_SessionClosedUnlock);
            Guid? expectedOwner;
            if (useDefault)
            {
                await using var lookup = vault.CreateDbContext();
                expectedOwner = (await lookup.Settings.AsNoTracking().FirstOrDefaultAsync())?.DefaultOwnerAccountId;
            }
            else
            {
                expectedOwner = ownerAccountId;
            }
            await using var accountLease = await _accountCoordinator.AcquireAsync(
                expectedOwner is Guid expectedId ? [expectedId] : []);
            await _gate.WaitAsync();
            var released = false;
            try
            {
                if (!IsAuthorized)
                    throw new UserSafeException(Strings.Dock_SessionClosedUnlock);
                await using var db = vault.CreateDbContext();
                await EnforceEditingInactivityAsync(db);
                if (!IsEditingUnlocked)
                    throw new UserSafeException(Strings.Dock_UnlockEditsWithPassword);
                var now = clock.GetUtcNow();
                var settings = await db.Settings.FirstOrDefaultAsync();
                var selectedOwner = useDefault ? settings?.DefaultOwnerAccountId : ownerAccountId;
                if (selectedOwner != expectedOwner)
                {
                    _gate.Release();
                    released = true;
                    continue;
                }
                if (selectedOwner is null && settings?.AllowLocalContext == false)
                    throw new UserSafeException(Strings.Dock_LocalAccountDisabled);
                if (selectedOwner is Guid selected && !await db.ConnectedAccounts.AnyAsync(a => a.Id == selected))
                    throw new UserSafeException(Strings.Dock_ChosenAccountNotConnected);
                if (selectedOwner is Guid quiescedOwner && _quiescedOwnerIds.Contains(quiescedOwner))
                    throw new UserSafeException(Strings.Dock_AccountRemovingCannotReceiveTasks);
                var defaultList = await db.TaskListSources.AsNoTracking()
                    .Where(list => list.ConnectedAccountId == selectedOwner)
                    .OrderByDescending(list => list.IsDefault)
                    .ThenBy(list => list.Name)
                    .FirstOrDefaultAsync();
                var task = new TodoTask
                {
                    Title = title,
                    DueDate = null,
                    TaskListSourceId = defaultList?.Id,
                    ListName = defaultList?.Name ?? Strings.Core_MyTasks,
                    UpdatedAtUtc = now,
                    SyncState = selectedOwner is null ? SyncState.Synced : SyncState.Pending,
                    OwnerAccountId = selectedOwner
                };
                db.TodoTasks.Add(task);
                var state = await GetStateAsync(db);
                var queue = ParseQueue(state.QueueJson);
                queue.Add(new FocusQueuePin(task.Id, now));
                state.QueueJson = JsonSerializer.Serialize(queue);
                await db.SaveChangesAsync();
                _lastCompletion = null;
                _lastError = null;
                _gate.Release();
                released = true;
                Changed?.Invoke(this, EventArgs.Empty);
                TasksChanged?.Invoke(this, EventArgs.Empty);
                return task.Id;
            }
            catch (Exception ex)
            {
                AppDiagnosticLog.Default.RecordException(nameof(FocusDockService), "CreateTaskCoreAsync", ex);
                _lastError = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_DockOperationFailed, Strings.Error_Cancelled);
                throw;
            }
            finally
            {
                if (!released)
                    _gate.Release();
            }
        }
        throw new UserSafeException(Strings.Dock_DefaultAccountChanged);
    }

    public Task PinAsync(Guid taskId) => RunProtectedAsync(async db =>
    {
        var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == taskId && !t.IsCompleted)
            ?? throw new UserSafeException(Strings.Dock_TaskUnavailable);
        if (_quiescedTaskIds.Contains(task.Id) || (task.OwnerAccountId is Guid ownerId && _quiescedOwnerIds.Contains(ownerId)))
            throw new UserSafeException(Strings.Dock_TaskAccountRemoving);
        var state = await GetStateAsync(db);
        var queue = ParseQueue(state.QueueJson);
        if (!queue.Any(p => p.TaskId == taskId))
        {
            queue.Add(new FocusQueuePin(task.Id, clock.GetUtcNow()));
            state.QueueJson = JsonSerializer.Serialize(queue);
            await db.SaveChangesAsync();
        }
        return true;
    }, taskId);

    public Task UnpinAsync(Guid taskId) => RunProtectedAsync(async db =>
    {
        var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == taskId);
        if (task is not null)
            EnsureOwnerNotQuiesced(task);
        var state = await GetStateAsync(db);
        var queue = ParseQueue(state.QueueJson);
        if (state.ActiveTaskId == taskId)
        {
            Checkpoint(db, state);
            EndActiveSegment(db, state);
            state.IsRunning = false;
            state.ActiveTaskId = null;
            _runningSince = null;
        }
        queue.RemoveAll(p => p.TaskId == taskId);
        var stack = ParseStack(state.ReturnStackJson);
        stack.RemoveAll(id => id == taskId);
        state.ReturnStackJson = JsonSerializer.Serialize(stack);
        if (state.ResumeTaskId == taskId)
            state.ResumeTaskId = null;
        OfferPrevious(state, stack, queue);
        state.QueueJson = JsonSerializer.Serialize(queue);
        await db.SaveChangesAsync();
        return true;
    }, taskId);

    public Task MoveAsync(Guid taskId, int direction) => RunProtectedAsync(async db =>
    {
        var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == taskId);
        if (task is not null)
            EnsureOwnerNotQuiesced(task);
        var state = await GetStateAsync(db);
        var queue = ParseQueue(state.QueueJson);
        var index = queue.FindIndex(p => p.TaskId == taskId);
        var destination = index + Math.Sign(direction);
        if (index >= 0 && destination >= 0 && destination < queue.Count)
        {
            (queue[index], queue[destination]) = (queue[destination], queue[index]);
            state.QueueJson = JsonSerializer.Serialize(queue);
            await db.SaveChangesAsync();
        }
        return true;
    }, taskId);

    public Task StartAsync(Guid taskId) => RunAsync(async db =>
    {
        var state = await GetStateAsync(db);
        var queue = ParseQueue(state.QueueJson);
        if (!queue.Any(p => p.TaskId == taskId))
            throw new UserSafeException(Strings.Dock_PinTaskBeforeStart);
        var targetTask = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == taskId)
            ?? throw new UserSafeException(Strings.Dock_TaskNoLongerExists);
        if (_quiescedTaskIds.Contains(targetTask.Id) || (targetTask.OwnerAccountId is Guid targetOwner && _quiescedOwnerIds.Contains(targetOwner)))
            throw new UserSafeException(Strings.Dock_TaskAccountRemoving);
        if (state.ActiveTaskId == taskId && state.IsRunning)
        { _editingUnlocked = false; _lastProtectedActivityUtc = null; return true; }
        if (state.IsRunning)
            Checkpoint(db, state);
        EndActiveSegment(db, state);
        var stack = ParseStack(state.ReturnStackJson);
        if (state.ActiveTaskId is Guid previous && previous != taskId && queue.Any(p => p.TaskId == previous))
            stack.Add(previous);
        if (state.ResumeTaskId is Guid offered && offered != taskId && queue.Any(p => p.TaskId == offered))
            stack.Add(offered);
        state.ReturnStackJson = JsonSerializer.Serialize(stack);
        state.ResumeTaskId = null;
        state.ActiveTaskId = taskId;
        var task = targetTask;
        var segment = new FocusTimeSegment
        {
            TaskId = task.Id,
            OwnerAccountId = task.OwnerAccountId,
            TaskTitle = task.Title,
            StartedAtUtc = clock.GetUtcNow(),
            UpdatedAtUtc = clock.GetUtcNow()
        };
        db.FocusTimeSegments.Add(segment);
        state.ActiveSegmentId = segment.Id;
        state.IsRunning = true;
        state.CheckpointUtc = clock.GetUtcNow();
        await db.SaveChangesAsync();
        _runningSince = clock.GetTimestamp();
        _editingUnlocked = false;
        _lastProtectedActivityUtc = null;
        _lastCompletion = null;
        return true;
    }, taskMutationId: taskId, lockActiveTask: true);

    public Task PauseAsync() => RunAsync(async db =>
    {
        var state = await GetStateAsync(db);
        if (state.IsRunning)
        {
            Checkpoint(db, state);
            state.IsRunning = false;
            EndActiveSegment(db, state);
            await db.SaveChangesAsync();
            _runningSince = null;
        }
        return true;
    }, lockActiveTask: true);

    public Task ResumeAsync() => RunAsync(async db =>
    {
        var state = await GetStateAsync(db);
        if (state.IsRunning)
        { _editingUnlocked = false; _lastProtectedActivityUtc = null; return true; }
        var target = state.ResumeTaskId ?? state.ActiveTaskId;
        if (target is null)
            return true;
        if (!ParseQueue(state.QueueJson).Any(p => p.TaskId == target))
            return true;
        var resumedTask = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == target)
            ?? throw new UserSafeException(Strings.Dock_TaskNoLongerExists);
        if (_quiescedTaskIds.Contains(resumedTask.Id) || (resumedTask.OwnerAccountId is Guid resumeOwner && _quiescedOwnerIds.Contains(resumeOwner)))
            throw new UserSafeException(Strings.Dock_TaskAccountRemoving);
        state.ActiveTaskId = target;
        state.ResumeTaskId = null;
        state.IsRunning = true;
        var segment = new FocusTimeSegment
        {
            TaskId = resumedTask.Id,
            OwnerAccountId = resumedTask.OwnerAccountId,
            TaskTitle = resumedTask.Title,
            StartedAtUtc = clock.GetUtcNow(),
            UpdatedAtUtc = clock.GetUtcNow()
        };
        db.FocusTimeSegments.Add(segment);
        state.ActiveSegmentId = segment.Id;
        state.CheckpointUtc = clock.GetUtcNow();
        await db.SaveChangesAsync();
        _runningSince = clock.GetTimestamp();
        _editingUnlocked = false;
        _lastProtectedActivityUtc = null;
        _lastCompletion = null;
        return true;
    }, lockActiveTask: true);

    public Task<DateOnly?> CompleteAsync(Guid taskId) => RunProtectedMutationAsync(async db =>
    {
        var state = await GetStateAsync(db);
        var queue = ParseQueue(state.QueueJson);
        var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == taskId)
            ?? throw new UserSafeException(Strings.Dock_TaskNotFound);
        EnsureOwnerNotQuiesced(task);
        var originalIndex = queue.FindIndex(p => p.TaskId == taskId);
        var originalPin = originalIndex >= 0 ? queue[originalIndex] : new FocusQueuePin(taskId, clock.GetUtcNow());
        var oldActive = state.ActiveTaskId;
        var oldResume = state.ResumeTaskId;
        var oldStack = state.ReturnStackJson;
        var oldDueDate = task.DueDate;
        var oldCompleted = task.IsCompleted;
        var oldCompletedAt = task.CompletedAtUtc;
        var oldSubtasks = task.SubtasksJson;
        var oldSyncState = task.SyncState;
        if (state.ActiveTaskId == taskId)
        { Checkpoint(db, state); EndActiveSegment(db, state); }
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var next = FocusTaskCompletion.Complete(task, now, today);
        var entry = await GetTimeEntryAsync(db, task);
        entry.TaskTitle = task.Title;
        queue.RemoveAll(p => p.TaskId == taskId);
        state.QueueJson = JsonSerializer.Serialize(queue);
        var stack = ParseStack(state.ReturnStackJson);
        stack.RemoveAll(id => id == taskId);
        if (state.ActiveTaskId == taskId)
        {
            state.ActiveTaskId = null;
            state.IsRunning = false;
            EndActiveSegment(db, state);
            _runningSince = null;
            OfferPrevious(state, stack, queue);
        }
        else if (state.ResumeTaskId == taskId)
            state.ResumeTaskId = null;
        state.ReturnStackJson = JsonSerializer.Serialize(stack);
        await db.SaveChangesAsync();
        _lastCompletion = new FocusUndo(taskId, task.Title, oldDueDate, oldCompleted, oldCompletedAt,
            oldSubtasks, oldSyncState, now, originalPin, originalIndex, oldActive, oldResume, oldStack,
            state.ActiveTaskId, state.ResumeTaskId, state.ReturnStackJson);
        return next;
    }, taskId);

    public Task UndoLastCompletionAsync() => RunProtectedMutationAsync(async db =>
    {
        var undo = _lastCompletion ?? throw new UserSafeException(Strings.Dock_NoCompletionToUndo);
        var state = await GetStateAsync(db);
        var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == undo.TaskId)
            ?? throw new UserSafeException(Strings.Dock_TaskNoLongerExists);
        EnsureOwnerNotQuiesced(task);
        if (task.CompletedAtUtc != undo.CompletionAtUtc || state.ActiveTaskId != undo.ActiveAfter
            || state.ResumeTaskId != undo.ResumeAfter || state.ReturnStackJson != undo.StackAfter)
            throw new UserSafeException(Strings.Dock_TaskOrFocusChangedAfterCompletion);

        task.DueDate = undo.DueDate;
        task.IsCompleted = undo.IsCompleted;
        task.CompletedAtUtc = undo.CompletedAtUtc;
        task.SubtasksJson = undo.SubtasksJson;
        task.SyncState = undo.SyncState;
        task.UpdatedAtUtc = clock.GetUtcNow();
        var queue = ParseQueue(state.QueueJson);
        if (!queue.Any(p => p.TaskId == undo.TaskId))
            queue.Insert(Math.Clamp(undo.QueueIndex, 0, queue.Count), undo.Pin);
        state.QueueJson = JsonSerializer.Serialize(queue);
        if (undo.PreviousActiveTaskId == undo.TaskId)
        {
            state.ActiveTaskId = undo.TaskId;
            state.IsRunning = false;
            _runningSince = null;
            state.ResumeTaskId = undo.PreviousResumeTaskId;
            state.ReturnStackJson = undo.PreviousStackJson;
        }
        await db.SaveChangesAsync();
        _lastCompletion = null;
        return true;
    }, _lastCompletion?.TaskId, lockActiveTask: _lastCompletion is null);

    public Task EditAsync(Guid taskId, string title, string? notes) => RunProtectedMutationAsync(async db =>
    {
        title = title.Trim();
        if (title.Length == 0)
            throw new UserSafeException(Strings.Dock_EnterTaskTitle);
        var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == taskId)
            ?? throw new UserSafeException(Strings.Dock_TaskNotFound);
        EnsureOwnerNotQuiesced(task);
        task.Title = title;
        task.Notes = notes;
        task.UpdatedAtUtc = clock.GetUtcNow();
        if (!string.IsNullOrWhiteSpace(task.ExternalTaskId) && task.SyncState != SyncState.NeedsAttention)
            task.SyncState = SyncState.Pending;
        var entry = await db.FocusTimeEntries.FirstOrDefaultAsync(e => e.TaskId == taskId);
        if (entry is not null)
            entry.TaskTitle = title;
        await db.SaveChangesAsync();
        return true;
    }, taskId);

    public Task AdjustMinutesAsync(Guid taskId, int minutes) => RunProtectedAsync(async db =>
    {
        var state = await GetStateAsync(db);
        if (state.ActiveTaskId == taskId && state.IsRunning)
            Checkpoint(db, state);
        var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == taskId)
            ?? throw new UserSafeException(Strings.Dock_TaskNotFound);
        EnsureOwnerNotQuiesced(task);
        var entry = await GetTimeEntryAsync(db, task);
        entry.ElapsedTicks = Math.Max(0, AddTicks(entry.ElapsedTicks, TimeSpan.FromMinutes(minutes).Ticks));
        entry.UpdatedAtUtc = clock.GetUtcNow();
        var now = clock.GetUtcNow();
        db.FocusTimeSegments.Add(new FocusTimeSegment
        {
            TaskId = task.Id,
            OwnerAccountId = task.OwnerAccountId,
            TaskTitle = task.Title,
            StartedAtUtc = now,
            EndedAtUtc = now,
            ElapsedTicks = TimeSpan.FromMinutes(minutes).Ticks,
            IsAdjustment = true,
            UpdatedAtUtc = now
        });
        await db.SaveChangesAsync();
        return true;
    }, taskId);

    public Task CheckpointAsync() => RunAsync(async db =>
    {
        var state = await GetStateAsync(db);
        if (state.IsRunning)
        {
            Checkpoint(db, state);
            await db.SaveChangesAsync();
        }
        return true;
    }, lockActiveTask: true);

    public Task SuspendAsync() => PauseAsync();

    private async Task CheckpointLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                try
                { await CheckpointAsync(); _lastError = null; }
                catch (Exception ex)
                {
                    AppDiagnosticLog.Default.RecordException(nameof(FocusDockService), "CheckpointLoopAsync", ex);
                    _lastError = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_DockSaveTimeFailed, Strings.Error_Cancelled);
                    Changed?.Invoke(this, EventArgs.Empty);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task<T> RunAsync<T>(Func<MeridianDeskDbContext, Task<T>> operation, bool notify = true,
        Guid? taskMutationId = null, bool lockActiveTask = false)
    {
        if (!taskMutationId.HasValue && !lockActiveTask)
        {
            await _gate.WaitAsync();
            var runningBefore = _runningSince;
            try
            {
                if (!IsAuthorized)
                    throw new UserSafeException(Strings.Dock_SessionClosedUnlock);
                await using var db = vault.CreateDbContext();
                var result = await operation(db);
                if (notify)
                    _lastError = null;
                return result;
            }
            catch (Exception ex)
            {
                AppDiagnosticLog.Default.RecordException(nameof(FocusDockService), "RunAsync", ex);
                _runningSince = runningBefore;
                _lastError = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_DockOperationFailed, Strings.Error_Cancelled);
                throw;
            }
            finally
            {
                _gate.Release();
                if (notify)
                    Changed?.Invoke(this, EventArgs.Empty);
            }
        }

        // Strict lock order: AccountOperationCoordinator -> FocusDockService._gate -> RecordMutationCoordinator.
        for (var attempt = 0; attempt < 6; attempt++)
        {
            if (!IsAuthorized)
                throw new UserSafeException(Strings.Dock_SessionClosedUnlock);
            HashSet<Guid> expectedTasks;
            HashSet<Guid> expectedAccounts;
            await using (var lookup = vault.CreateDbContext())
            {
                expectedTasks = await CollectTaskIdsInDbAsync(lookup, taskMutationId, lockActiveTask);
                expectedAccounts = await CollectAccountIdsForTasksAsync(lookup, expectedTasks);
            }

            await using var accountLease = await _accountCoordinator.AcquireAsync(expectedAccounts);
            await _gate.WaitAsync();
            var runningBefore = _runningSince;
            var gateReleased = false;
            try
            {
                if (!IsAuthorized)
                    throw new UserSafeException(Strings.Dock_SessionClosedUnlock);
                await using var db = vault.CreateDbContext();
                var currentTasks = await CollectTaskIdsInDbAsync(db, taskMutationId, lockActiveTask);
                var currentAccounts = await CollectAccountIdsForTasksAsync(db, currentTasks);
                if (!currentTasks.SetEquals(expectedTasks) || !currentAccounts.IsSubsetOf(expectedAccounts))
                {
                    _gate.Release();
                    gateReleased = true;
                    continue;
                }

                IAsyncDisposable? mutationLease = null;
                try
                {
                    foreach (var mutationId in currentTasks.OrderBy(id => id))
                    {
                        var nextLease = await _recordMutations.AcquireAsync(TransferRecordKind.Task, mutationId);
                        mutationLease = mutationLease is null ? nextLease : new CompositeLease(mutationLease, nextLease);
                    }
                }
                catch
                {
                    if (mutationLease is not null)
                        await mutationLease.DisposeAsync();
                    throw;
                }

                T result;
                try
                { result = await operation(db); }
                finally { if (mutationLease is not null) await mutationLease.DisposeAsync(); }
                if (notify)
                    _lastError = null;
                _gate.Release();
                gateReleased = true;
                if (notify)
                    Changed?.Invoke(this, EventArgs.Empty);
                return result;
            }
            catch (Exception ex)
            {
                AppDiagnosticLog.Default.RecordException(nameof(FocusDockService), "RunAsyncLocked", ex);
                _runningSince = runningBefore;
                _lastError = ErrorSanitizer.ToUserSafeMessage(ex, Strings.Error_DockOperationFailed, Strings.Error_Cancelled);
                if (!gateReleased)
                {
                    _gate.Release();
                    gateReleased = true;
                }
                if (notify)
                    Changed?.Invoke(this, EventArgs.Empty);
                throw;
            }
            finally
            {
                if (!gateReleased)
                    _gate.Release();
            }
        }
        throw new UserSafeException(Strings.Dock_TaskOrAccountChangedRepeatedly);
    }

    private static async Task<HashSet<Guid>> CollectTaskIdsInDbAsync(
        MeridianDeskDbContext db, Guid? taskMutationId, bool lockActiveTask)
    {
        var ids = new HashSet<Guid>();
        if (taskMutationId is Guid id)
            ids.Add(id);
        if (lockActiveTask)
        {
            var state = await db.FocusDockStates.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1);
            if (state?.ActiveTaskId is Guid activeId)
                ids.Add(activeId);
            if (state?.ResumeTaskId is Guid resumeId)
                ids.Add(resumeId);
        }
        return ids;
    }

    private static async Task<HashSet<Guid>> CollectAccountIdsForTasksAsync(
        MeridianDeskDbContext db, IReadOnlyCollection<Guid> taskIds)
    {
        var accountIds = new HashSet<Guid>();
        if (taskIds.Count == 0)
            return accountIds;
        var owners = await db.TodoTasks.AsNoTracking()
            .Where(t => taskIds.Contains(t.Id) && t.OwnerAccountId.HasValue)
            .Select(t => t.OwnerAccountId!.Value)
            .ToListAsync();
        accountIds.UnionWith(owners);
        var activeTransfers = await db.RecordTransferOperations.AsNoTracking()
            .Where(op => op.RecordKind == TransferRecordKind.Task && taskIds.Contains(op.RecordId) &&
                         op.State != TransferOperationState.Completed && op.State != TransferOperationState.Cancelled)
            .Select(op => new { op.SourceAccountId, op.DestinationAccountId })
            .ToListAsync();
        foreach (var transfer in activeTransfers)
        {
            if (transfer.SourceAccountId is Guid source)
                accountIds.Add(source);
            if (transfer.DestinationAccountId is Guid dest)
                accountIds.Add(dest);
        }
        return accountIds;
    }

    private async Task EnforceEditingInactivityAsync(MeridianDeskDbContext db)
    {
        if (!_editingUnlocked || _lastProtectedActivityUtc is not DateTimeOffset last)
            return;
        var idleMinutes = await db.Settings.AsNoTracking().Select(s => (int?)s.IdleLockMinutes).FirstOrDefaultAsync() ?? 5;
        if (idleMinutes > 0 && clock.GetUtcNow() - last >= TimeSpan.FromMinutes(idleMinutes))
        {
            _editingUnlocked = false;
            _lastProtectedActivityUtc = null;
            return;
        }
        _lastProtectedActivityUtc = clock.GetUtcNow();
    }

    private void OnVaultStateChanged(object? sender, EventArgs e)
    {
        if (vault.IsUiLocked)
            LockEditing();
        if (!vault.IsVaultOpened)
            Revoke();
    }

    private void EnsureOwnerNotQuiesced(TodoTask task)
    {
        if (_quiescedTaskIds.Contains(task.Id) || (task.OwnerAccountId is Guid ownerId && _quiescedOwnerIds.Contains(ownerId)))
            throw new UserSafeException(Strings.Dock_TaskAccountRemoving);
    }

    private Task<T> RunProtectedAsync<T>(Func<MeridianDeskDbContext, Task<T>> operation, Guid? taskMutationId = null) => RunAsync(async db =>
    {
        await EnforceEditingInactivityAsync(db);
        if (!IsEditingUnlocked)
            throw new UserSafeException(Strings.Dock_UnlockEditsWithPassword);
        return await operation(db);
    }, taskMutationId: taskMutationId);

    private async Task<T> RunProtectedMutationAsync<T>(Func<MeridianDeskDbContext, Task<T>> operation, Guid? taskMutationId = null, bool lockActiveTask = false)
    {
        var result = taskMutationId is null && lockActiveTask
            ? await RunAsync(async db =>
            {
                await EnforceEditingInactivityAsync(db);
                if (!IsEditingUnlocked)
                    throw new UserSafeException(Strings.Dock_UnlockEditsWithPassword);
                return await operation(db);
            }, lockActiveTask: true)
            : await RunProtectedAsync(operation, taskMutationId);
        TasksChanged?.Invoke(this, EventArgs.Empty);
        return result;
    }

    private sealed class CompositeLease(IAsyncDisposable first, IAsyncDisposable second) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await second.DisposeAsync();
            await first.DisposeAsync();
        }
    }

    private async Task<bool> ReconcileAsync(MeridianDeskDbContext db, FocusDockState state, List<FocusQueuePin> queue)
    {
        var tasks = await db.TodoTasks.AsNoTracking().ToDictionaryAsync(t => t.Id);
        var removed = queue.Where(p => !tasks.TryGetValue(p.TaskId, out var task)
            || task.IsCompleted || (task.CompletedAtUtc is DateTimeOffset completed && completed > p.PinnedAtUtc))
            .Select(p => p.TaskId).ToHashSet();
        if (removed.Count == 0)
            return false;
        if (state.ActiveTaskId is Guid active && removed.Contains(active))
        {
            Checkpoint(db, state);
            state.IsRunning = false;
            EndActiveSegment(db, state);
            state.ActiveTaskId = null;
            _runningSince = null;
        }
        queue.RemoveAll(p => removed.Contains(p.TaskId));
        state.QueueJson = JsonSerializer.Serialize(queue);
        var stack = ParseStack(state.ReturnStackJson);
        stack.RemoveAll(id => removed.Contains(id));
        if (state.ResumeTaskId is Guid offered && removed.Contains(offered))
            state.ResumeTaskId = null;
        OfferPrevious(state, stack, queue);
        state.ReturnStackJson = JsonSerializer.Serialize(stack);
        return true;
    }

    private void Checkpoint(MeridianDeskDbContext db, FocusDockState state)
    {
        if (!state.IsRunning || state.ActiveTaskId is not Guid taskId || _runningSince is not long start)
            return;
        var runningTask = db.TodoTasks.Local.FirstOrDefault(t => t.Id == taskId)
            ?? db.TodoTasks.FirstOrDefault(t => t.Id == taskId);
        if (runningTask is null || _quiescedTaskIds.Contains(taskId)
            || (runningTask.OwnerAccountId is Guid ownerId && _quiescedOwnerIds.Contains(ownerId)))
        {
            EndActiveSegment(db, state);
            state.IsRunning = false;
            state.ActiveTaskId = null;
            _runningSince = null;
            return;
        }
        var elapsed = Math.Max(0, clock.GetElapsedTime(start).Ticks);
        var entry = db.FocusTimeEntries.Local.FirstOrDefault(e => e.TaskId == taskId)
            ?? db.FocusTimeEntries.FirstOrDefault(e => e.TaskId == taskId);
        if (entry is null)
        {
            entry = new FocusTimeEntry { TaskId = taskId, TaskTitle = runningTask.Title };
            db.FocusTimeEntries.Add(entry);
        }
        entry.ElapsedTicks = AddTicks(entry.ElapsedTicks, elapsed);
        entry.UpdatedAtUtc = clock.GetUtcNow();
        if (state.ActiveSegmentId is Guid segmentId)
        {
            var segment = db.FocusTimeSegments.Local.FirstOrDefault(s => s.Id == segmentId)
                ?? db.FocusTimeSegments.FirstOrDefault(s => s.Id == segmentId);
            if (segment is not null)
            {
                segment.ElapsedTicks = AddTicks(segment.ElapsedTicks, elapsed);
                segment.UpdatedAtUtc = entry.UpdatedAtUtc;
                segment.SyncState = SyncState.Pending;
            }
        }
        state.CheckpointUtc = entry.UpdatedAtUtc;
        _runningSince = clock.GetTimestamp();
    }

    private void EndActiveSegment(MeridianDeskDbContext db, FocusDockState state)
    {
        if (state.ActiveSegmentId is not Guid segmentId)
            return;
        var segment = db.FocusTimeSegments.Local.FirstOrDefault(s => s.Id == segmentId)
            ?? db.FocusTimeSegments.FirstOrDefault(s => s.Id == segmentId);
        if (segment is not null)
        {
            segment.EndedAtUtc = clock.GetUtcNow();
            segment.UpdatedAtUtc = segment.EndedAtUtc.Value;
            segment.SyncState = SyncState.Pending;
        }
        state.ActiveSegmentId = null;
    }

    private static long AddTicks(long current, long addition) =>
        addition > 0 && current > long.MaxValue - addition ? long.MaxValue : current + addition;

    private static async Task<FocusDockState> GetStateAsync(MeridianDeskDbContext db)
    {
        var state = await db.FocusDockStates.FirstOrDefaultAsync(x => x.Id == 1);
        if (state is not null)
            return state;
        state = new FocusDockState();
        db.FocusDockStates.Add(state);
        return state;
    }

    private static async Task<FocusTimeEntry> GetTimeEntryAsync(MeridianDeskDbContext db, TodoTask task)
    {
        var entry = db.FocusTimeEntries.Local.FirstOrDefault(x => x.TaskId == task.Id)
            ?? await db.FocusTimeEntries.FirstOrDefaultAsync(x => x.TaskId == task.Id);
        if (entry is not null)
            return entry;
        entry = new FocusTimeEntry { TaskId = task.Id, TaskTitle = task.Title };
        db.FocusTimeEntries.Add(entry);
        return entry;
    }

    private static List<FocusQueuePin> ParseQueue(string json) =>
        JsonSerializer.Deserialize<List<FocusQueuePin>>(json) ?? [];

    private static List<Guid> ParseStack(string json) =>
        JsonSerializer.Deserialize<List<Guid>>(json) ?? [];

    private static void OfferPrevious(FocusDockState state, List<Guid> stack, List<FocusQueuePin> queue)
    {
        if (state.ActiveTaskId is not null || state.ResumeTaskId is not null)
            return;
        while (stack.Count > 0)
        {
            var candidate = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            if (queue.Any(p => p.TaskId == candidate))
            {
                state.ResumeTaskId = candidate;
                return;
            }
        }
    }

    public void Dispose()
    {
        if (_subscribedVaultState)
            vault.StateChanged -= OnVaultStateChanged;
        Revoke();
        _gate.Dispose();
    }
}
