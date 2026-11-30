using System.Reactive.Linq;
using System.Reactive.Subjects;

using FluentResults;

using Microsoft.Extensions.Logging;

using SemiStep.Core.Plc.S7.Protocol;
using SemiStep.Core.Plc.State;
using SemiStep.Core.Recipes;

namespace SemiStep.Core.Plc.Sync;

/// <summary>
/// The sync state machine: status, debounce, pending recipe, in-flight attempt, its write token and the write
/// pause under one state lock.
/// </summary>
internal sealed class PlcSyncCoordinator : IPlcSyncService, IDisposable
{
	private static readonly TimeSpan _debounceDelay = TimeSpan.FromSeconds(1);
	private static readonly TimeSpan _disposeWaitTimeout = TimeSpan.FromSeconds(5);

	// Lock order: _emissionGate, then _stateLock.
	// OnNext runs under the gate only, so state getters never wait on a subscriber.
	private readonly Lock _emissionGate = new();
	private readonly Lock _stateLock = new();
	private readonly BehaviorSubject<PlcSessionSnapshot> _subject = new(
		PlcSessionSnapshot.InitialState);
	private readonly Subject<IError> _faults = new();
	private readonly PlcSyncExecutor _executor;
	private readonly ILogger<PlcSyncCoordinator> _logger;
	private readonly IDisposable _runEndSubscription;

	// Guarded by _stateLock; written from the UI caller, the sync pool task, the S7 connection callback
	// and the execution monitor poll.
	private PlcConnectionState _connectionState = PlcConnectionState.Disconnected;
	private bool _isSyncEnabled;
	private PlcSyncStatus _status = PlcSyncStatus.Idle;
	private Recipe? _pendingRecipe;
	private bool _isLatestRecipeValid = true;
	private bool _isParkedUntilRunEnd;
	private bool _hasRunEndedDuringAttempt;
	private bool _isWritePaused;
	private bool _hasRecipeSincePauseStart;
	private bool _isConfirmedCurrent;
	private long _recipeVersion;
	private long _attemptRecipeVersion;
	private bool _isAttemptRecipeConsumed;
	private TaskCompletionSource<Result>? _sendNow;
	private bool _isSendWriteUnfinished;
	private CancellationTokenSource? _debounceCts;
	private CancellationTokenSource? _runningAttempt;
	private CancellationTokenSource? _writeCts;
	private Task? _syncTask;
	private bool _disposed;

	public PlcSyncCoordinator(
		PlcTransactionExecutor transactionExecutor,
		IS7Connection connection,
		IS7ExecutionStream executionStream,
		ILoggerFactory loggerFactory)
	{
		_executor = new PlcSyncExecutor(
			transactionExecutor,
			connection,
			loggerFactory.CreateLogger<PlcSyncExecutor>());
		_logger = loggerFactory.CreateLogger<PlcSyncCoordinator>();
		_runEndSubscription = executionStream.ExecutionState
			.Select(info => info.RecipeActive)
			.DistinctUntilChanged()
			.Skip(1)
			.Where(isActive => !isActive)
			.Subscribe(
				_ => OnRunEnded(),
				ex => _logger.LogError(ex, "Execution state stream failed"));
	}

	public bool IsSyncEnabled
	{
		get
		{
			lock (_stateLock)
			{
				return _isSyncEnabled;
			}
		}
	}

	public PlcSyncStatus Status
	{
		get
		{
			lock (_stateLock)
			{
				return _status;
			}
		}
	}

	public PlcSessionSnapshot Snapshot
	{
		get
		{
			lock (_stateLock)
			{
				return SnapshotLocked();
			}
		}
	}

	public bool IsInSync
	{
		get
		{
			lock (_stateLock)
			{
				return IsInSyncLocked();
			}
		}
	}

	public IObservable<PlcSessionSnapshot> PlcState => _subject;

	public IObservable<IError> Faults => _faults;

	/// <summary>
	/// Ignored while sync is off: the caller checks the flag before it notifies, and a turn-off can land in between.
	/// </summary>
	public void NotifyRecipeChanged(Recipe recipe, bool isValid)
	{
		if (!isValid)
		{
			Transition(() =>
			{
				if (!_isSyncEnabled)
				{
					return default;
				}

				_pendingRecipe = null;
				_isLatestRecipeValid = false;
				_hasRecipeSincePauseStart = true;
				EndConfirmationLocked();
				return new TransitionResult(SetStatusLocked(PlcSyncStatus.OutOfSync), null, null);
			});
			return;
		}

		StartDebounceWhen(() =>
		{
			if (!_isSyncEnabled)
			{
				return false;
			}

			EndConfirmationLocked();
			_pendingRecipe = recipe;
			_isLatestRecipeValid = true;
			_hasRecipeSincePauseStart = true;
			if (_isWritePaused)
			{
				_logger.LogDebug("Write pause holds, keeping the new recipe");
				return false;
			}

			if (_runningAttempt is null)
			{
				return true;
			}

			_logger.LogDebug("Sync in progress, queueing new recipe");
			return false;
		});
	}

	/// <summary>Sync on starts a write pause; only a comparison outcome ends it.</summary>
	public void SetSyncEnabled(bool value)
	{
		Transition(() =>
		{
			_isSyncEnabled = value;
			var retired = value ? BeginWritePauseLocked() : null;
			_isWritePaused = value;
			return new TransitionResult(SnapshotLocked(), null, retired);
		});
	}

	public void EndWritePause(Recipe screenRecipe, bool isValid)
	{
		Transition(() =>
		{
			var isNotifiedDuringPause = _isWritePaused && _hasRecipeSincePauseStart;
			_isWritePaused = false;
			if (!isNotifiedDuringPause)
			{
				_pendingRecipe = isValid ? screenRecipe : null;
				_isLatestRecipeValid = isValid;
			}

			var snapshot = _isLatestRecipeValid ? null : SetStatusLocked(PlcSyncStatus.OutOfSync);
			var retired = _pendingRecipe is not null && _runningAttempt is null ? StartDebounceLocked() : null;
			return new TransitionResult(snapshot, null, retired);
		});
	}

	public void EndWritePauseWithoutWrite()
	{
		Transition(() =>
		{
			_isWritePaused = false;
			_pendingRecipe = null;
			return default;
		});
	}

	/// <summary>The PLC holds the screen recipe, warnings included, so nothing is left unwritten.</summary>
	public void ConfirmInSync()
	{
		Transition(() =>
		{
			_isLatestRecipeValid = true;
			_isConfirmedCurrent = true;
			return new TransitionResult(SetStatusLocked(PlcSyncStatus.Synced), null, null);
		});
	}

	/// <summary>
	/// An attempt still in its debounce restarts with no delay; a current write in flight ends first, and the newer
	/// recipe queued behind it follows with no delay. A failure carries <see cref="PlcRecipeMayBeIncomplete"/> when a
	/// write reached the PLC and did not finish.
	/// </summary>
	public async Task<Result> SendNowAsync(Recipe screenRecipe, CancellationToken ct)
	{
		Result? immediate = null;
		TaskCompletionSource<Result>? request = null;
		Transition(() =>
		{
			if (IsInSyncLocked())
			{
				immediate = Result.Ok();
				return default;
			}

			if (!_isSyncEnabled || _isWritePaused || !_isLatestRecipeValid)
			{
				immediate = Result.Fail(new WriteNotAllowedError());
				return default;
			}

			if (_sendNow is null)
			{
				_sendNow = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
				_isSendWriteUnfinished = _writeCts is not null;
			}

			request = _sendNow;
			if (IsCurrentAttemptPastDebounceLocked())
			{
				return default;
			}

			_pendingRecipe ??= screenRecipe;
			return new TransitionResult(null, null, StartDebounceLocked());
		});

		if (immediate is not null || request is null)
		{
			return immediate ?? Result.Fail(new WriteNotAllowedError());
		}

		try
		{
			return await request.Task.WaitAsync(ct);
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested)
		{
			lock (_stateLock)
			{
				if (ReferenceEquals(_sendNow, request))
				{
					_sendNow = null;
				}
			}

			throw;
		}
	}

	public void UpdateConnectionState(PlcConnectionState state)
	{
		Transition(() =>
		{
			_connectionState = state;
			return new TransitionResult(SnapshotLocked(), null, null);
		});
	}

	public void ResetForDisable()
	{
		Transition(() =>
		{
			FailSendNowLocked(new WriteNotAllowedError());
			return new TransitionResult(SetStatusLocked(PlcSyncStatus.Idle), null, CancelAttemptLocked());
		});
	}

	public void HandleConnectionLost()
	{
		Transition(() =>
		{
			var snapshot = _status == PlcSyncStatus.Syncing ? SetStatusLocked(PlcSyncStatus.Failed) : null;
			var fault = new ConnectionLostError();
			FailSendNowLocked(fault);
			return new TransitionResult(
				snapshot,
				fault,
				BeginWritePauseLocked(),
				TakeWriteSourceLocked());
		});
	}

	/// <summary>Drops a debounced write; the caller decides whether to cancel the token of a write in flight.</summary>
	private CancellationTokenSource? BeginWritePauseLocked()
	{
		_isWritePaused = true;
		_hasRecipeSincePauseStart = false;
		EndConfirmationLocked();

		return CancelAttemptLocked();
	}

	private bool IsInSyncLocked()
	{
		return _isSyncEnabled && !_isWritePaused && _isConfirmedCurrent;
	}

	/// <summary>An edit or a pause makes every earlier confirmation describe an older recipe.</summary>
	private void EndConfirmationLocked()
	{
		_recipeVersion++;
		_isConfirmedCurrent = false;
	}

	private void CompleteSendNowLocked(Result result)
	{
		var request = _sendNow;
		_sendNow = null;
		request?.TrySetResult(result);
	}

	private void FailSendNowLocked(IError fault)
	{
		var result = Result.Fail(fault);
		CompleteSendNowLocked(_isSendWriteUnfinished ? result.WithReason(new PlcRecipeMayBeIncomplete()) : result);
	}

	/// <summary>
	/// A stale attempt a pause retired may still write, but its outcome never counts, so send-now does not wait for it.
	/// </summary>
	private bool IsCurrentAttemptPastDebounceLocked()
	{
		return _runningAttempt is not null && ReferenceEquals(_runningAttempt, _debounceCts) && _isAttemptRecipeConsumed;
	}

	public async Task WaitForPendingSyncAsync(CancellationToken ct = default)
	{
		Task? taskToWait;
		lock (_stateLock)
		{
			taskToWait = _syncTask;
		}

		if (taskToWait is null)
		{
			return;
		}

		try
		{
			await taskToWait.WaitAsync(ct);
		}
		catch (OperationCanceledException) when (!ct.IsCancellationRequested)
		{
		}
	}

	public void Dispose()
	{
		CancellationTokenSource? debounceCts;
		Task? taskToWait;
		lock (_stateLock)
		{
			if (_disposed)
			{
				return;
			}

			_disposed = true;
			debounceCts = _debounceCts;
			taskToWait = _syncTask;
			_syncTask = null;
			FailSendNowLocked(new WriteNotAllowedError());
		}

		_runEndSubscription.Dispose();
		debounceCts?.Cancel();
		if (!SyncTaskEndedWithinDisposeBound(taskToWait))
		{
			_logger.LogWarning(
				"Sync attempt did not complete within {Timeout} during disposal; cancelling it",
				_disposeWaitTimeout);
			CancellationTokenSource? writeCts;
			lock (_stateLock)
			{
				writeCts = TakeWriteSourceLocked();
			}

			Retire(writeCts);
		}

		debounceCts?.Dispose();

		lock (_emissionGate)
		{
			_subject.OnCompleted();
			_subject.Dispose();
			_faults.OnCompleted();
			_faults.Dispose();
		}
	}

	private bool SyncTaskEndedWithinDisposeBound(Task? taskToWait)
	{
		if (taskToWait is null)
		{
			return true;
		}

		try
		{
			return taskToWait.Wait(_disposeWaitTimeout);
		}
		catch (AggregateException ex) when (ex.Flatten().InnerExceptions.All(e => e is OperationCanceledException))
		{
			return true;
		}
		catch (AggregateException ex)
		{
			_logger.LogWarning(ex, "Sync task did not complete cleanly during disposal");
			return true;
		}
	}

	private void StartDebounceWhen(Func<bool> shouldStartLocked)
	{
		Transition(() => shouldStartLocked() ? new TransitionResult(null, null, StartDebounceLocked()) : default);
	}

	private CancellationTokenSource? StartDebounceLocked()
	{
		var retired = _debounceCts;
		var attempt = new CancellationTokenSource();
		var ct = attempt.Token;
		var delay = _sendNow is null ? _debounceDelay : TimeSpan.Zero;
		_debounceCts = attempt;
		_runningAttempt = attempt;
		_isAttemptRecipeConsumed = false;
		_isParkedUntilRunEnd = false;
		_hasRunEndedDuringAttempt = false;
		_syncTask = Task.Run(() => RunAttemptAsync(attempt, delay, ct));

		return retired;
	}

	private CancellationTokenSource? CancelAttemptLocked()
	{
		var retired = _debounceCts;
		_debounceCts = null;
		_pendingRecipe = null;
		_isParkedUntilRunEnd = false;
		_hasRunEndedDuringAttempt = false;

		return retired;
	}

	private async Task RunAttemptAsync(CancellationTokenSource attempt, TimeSpan delay, CancellationToken ct)
	{
		try
		{
			await Task.Delay(delay, ct);
			await SyncPendingRecipeAsync(attempt, ct);
		}
		catch (OperationCanceledException)
		{
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Unhandled exception in sync task");
			ApplyFailure(attempt, new PlcCommandFailedError().CausedBy(ex));
		}
		finally
		{
			EndAttempt(attempt);
		}
	}

	private async Task SyncPendingRecipeAsync(CancellationTokenSource attempt, CancellationToken ct)
	{
		var recipeToSync = ConsumePendingRecipe(attempt);
		if (recipeToSync is null)
		{
			return;
		}

		var precheck = await _executor.CheckCanSyncAsync(ct);
		if (precheck is SyncPrecheckOutcome.Failed { Error: RecipeActiveError recipeActive })
		{
			ApplyOutcome(attempt, () => ParkUntilRunEndLocked(recipeToSync, recipeActive));
			return;
		}

		if (precheck is SyncPrecheckOutcome.Failed failed)
		{
			ApplyFailure(attempt, failed.Error);
			return;
		}

		if (precheck is not SyncPrecheckOutcome.Ready)
		{
			ApplyOutcome(
				attempt,
				() =>
				{
					FailSendNowLocked(new NotConnectedError());
					return default;
				});
			return;
		}

		var writeCts = new CancellationTokenSource();
		var writeToken = writeCts.Token;
		var isSyncing = ApplyOutcome(
			attempt,
			() =>
			{
				_writeCts = writeCts;
				_isSendWriteUnfinished |= _sendNow is not null;
				return new TransitionResult(SetStatusLocked(PlcSyncStatus.Syncing), null, null);
			});
		if (!isSyncing)
		{
			writeCts.Dispose();
			return;
		}

		await WriteAndApplyAsync(attempt, recipeToSync, writeCts, writeToken);
	}

	/// <summary>
	/// The write runs on its own token, so a reset or a dispose inside its bound never tears the transaction.
	/// </summary>
	private async Task WriteAndApplyAsync(
		CancellationTokenSource attempt,
		Recipe recipe,
		CancellationTokenSource writeCts,
		CancellationToken writeToken)
	{
		Result writeResult;
		try
		{
			writeResult = await _executor.WriteAsync(recipe, writeToken);
		}
		catch (OperationCanceledException)
		{
			_logger.LogWarning("Recipe write was cancelled; the PLC may hold an uncommitted recipe");
			throw;
		}
		finally
		{
			ReleaseWriteSource(writeCts);
		}

		if (writeResult.IsSuccess)
		{
			ApplyOutcome(attempt, CompleteWriteLocked);
			return;
		}

		var isCurrent = ApplyFailure(attempt, writeResult.Errors[0]);
		if (!isCurrent)
		{
			_logger.LogWarning(
				"Recipe write failed and its outcome was dropped as stale; the PLC may hold an uncommitted recipe");
		}
		else if (writeResult.HasError<NotConnectedError>())
		{
			_logger.LogWarning(
				"Recipe write failed: not connected to PLC; the PLC may hold an uncommitted recipe");
		}
	}

	private CancellationTokenSource? TakeWriteSourceLocked()
	{
		var writeCts = _writeCts;
		_writeCts = null;

		return writeCts;
	}

	/// <summary>Bypasses the disposed check, so a source the attempt still owns is disposed after Dispose.</summary>
	private void ReleaseWriteSource(CancellationTokenSource writeCts)
	{
		bool isOwned;
		lock (_stateLock)
		{
			isOwned = ReferenceEquals(_writeCts, writeCts);
			if (isOwned)
			{
				_writeCts = null;
			}
		}

		if (isOwned)
		{
			writeCts.Dispose();
		}
	}

	private Recipe? ConsumePendingRecipe(CancellationTokenSource attempt)
	{
		lock (_stateLock)
		{
			if (_disposed || !ReferenceEquals(_debounceCts, attempt))
			{
				return null;
			}

			var recipe = _pendingRecipe;
			_pendingRecipe = null;
			_attemptRecipeVersion = _recipeVersion;
			_isAttemptRecipeConsumed = true;
			return recipe;
		}
	}

	/// <summary>
	/// The PLC holds the current recipe only if no edit or pause came after the attempt took its recipe. A send-now
	/// with nothing newer queued ends here either way.
	/// </summary>
	private TransitionResult CompleteWriteLocked()
	{
		var snapshot = SetStatusLocked(PlcSyncStatus.Synced);
		_isConfirmedCurrent = _attemptRecipeVersion == _recipeVersion && _pendingRecipe is null && _isLatestRecipeValid;
		_isSendWriteUnfinished = false;
		if (IsInSyncLocked())
		{
			CompleteSendNowLocked(Result.Ok());
		}
		else if (_pendingRecipe is null)
		{
			FailSendNowLocked(new WriteNotAllowedError());
		}

		if (_pendingRecipe is null || _isWritePaused)
		{
			_runningAttempt = null;
			return new TransitionResult(snapshot, null, null);
		}

		_logger.LogDebug("Changes occurred during sync, starting new debounce");
		return new TransitionResult(snapshot, null, StartDebounceLocked());
	}

	private bool ApplyFailure(CancellationTokenSource attempt, IError fault)
	{
		return ApplyOutcome(attempt, () =>
		{
			_runningAttempt = null;
			FailSendNowLocked(fault);
			return new TransitionResult(SetStatusLocked(PlcSyncStatus.Failed), fault, null);
		});
	}

	private bool ApplyOutcome(CancellationTokenSource attempt, Func<TransitionResult> applyLocked)
	{
		var applied = false;
		Transition(() =>
		{
			if (!ReferenceEquals(_debounceCts, attempt))
			{
				return default;
			}

			applied = true;
			return applyLocked();
		});

		return applied;
	}

	/// <summary>Keeps the newest valid recipe for the run end, or retries at once if the run already ended.</summary>
	private TransitionResult ParkUntilRunEndLocked(Recipe recipeToSync, RecipeActiveError recipeActive)
	{
		_runningAttempt = null;
		FailSendNowLocked(recipeActive);
		if (_isLatestRecipeValid)
		{
			_pendingRecipe ??= recipeToSync;
		}

		if (_hasRunEndedDuringAttempt && _pendingRecipe is not null && !_isWritePaused)
		{
			return new TransitionResult(null, recipeActive, StartDebounceLocked());
		}

		_isParkedUntilRunEnd = true;
		return new TransitionResult(null, recipeActive, null);
	}

	/// <summary>Writes the recipe a run parked; the pre-check still decides whether the PLC takes it.</summary>
	private void OnRunEnded()
	{
		StartDebounceWhen(() =>
		{
			if (_runningAttempt is not null)
			{
				_hasRunEndedDuringAttempt = true;
				return false;
			}

			return _isParkedUntilRunEnd && _pendingRecipe is not null && !_isWritePaused;
		});
	}

	private void EndAttempt(CancellationTokenSource attempt)
	{
		StartDebounceWhen(() =>
		{
			if (!ReferenceEquals(_runningAttempt, attempt))
			{
				return false;
			}

			_runningAttempt = null;
			return _pendingRecipe is not null && !_isWritePaused;
		});
	}

	private void Transition(Func<TransitionResult> mutateLocked)
	{
		var result = default(TransitionResult);
		try
		{
			lock (_emissionGate)
			{
				lock (_stateLock)
				{
					if (_disposed)
					{
						return;
					}

					result = mutateLocked();
					result = result with
					{
						Snapshot = result.Snapshot is null ? ChangedSnapshotLocked() : SnapshotLocked()
					};
				}

				Emit(result);
			}
		}
		finally
		{
			Retire(result.Retired);
			Retire(result.RetiredWrite);
		}
	}

	private void Emit(TransitionResult result)
	{
		if (result.Snapshot is { } snapshot)
		{
			_subject.OnNext(snapshot);
		}

		if (result.Fault is { } fault)
		{
			_faults.OnNext(fault);
		}
	}

	private PlcSessionSnapshot? SetStatusLocked(PlcSyncStatus status)
	{
		if (_status == status)
		{
			return null;
		}

		_status = status;
		return SnapshotLocked();
	}

	private PlcSessionSnapshot SnapshotLocked()
	{
		return new PlcSessionSnapshot(_connectionState, _status, _isSyncEnabled, _isWritePaused, NotWrittenCauseLocked());
	}

	/// <summary>A pause or a park that changes without a status change still reaches subscribers.</summary>
	private PlcSessionSnapshot? ChangedSnapshotLocked()
	{
		var snapshot = SnapshotLocked();
		return snapshot == _subject.Value ? null : snapshot;
	}

	/// <summary>The status cannot tell: a write that started before the invalid edit still ends Synced.</summary>
	private PlcNotWrittenCause NotWrittenCauseLocked()
	{
		if (!_isLatestRecipeValid)
		{
			return PlcNotWrittenCause.Warnings;
		}

		return _isParkedUntilRunEnd && _pendingRecipe is not null
			? PlcNotWrittenCause.RunActive
			: PlcNotWrittenCause.None;
	}

	private static void Retire(CancellationTokenSource? retired)
	{
		retired?.Cancel();
		retired?.Dispose();
	}

	private readonly record struct TransitionResult(
		PlcSessionSnapshot? Snapshot,
		IError? Fault,
		CancellationTokenSource? Retired,
		CancellationTokenSource? RetiredWrite = null);
}
