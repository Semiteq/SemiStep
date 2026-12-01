using System.Reactive.Linq;
using System.Reactive.Subjects;

using FluentResults;

using Microsoft.Extensions.Logging;

using SemiStep.Core.Plc.State;
using SemiStep.Core.Recipes;

namespace SemiStep.Core.Plc.Sync;

/// <summary>
/// Runs every change of <see cref="PlcSyncState"/> under the state lock and emits its snapshot and fault under the
/// emission gate. <see cref="PlcSyncAttemptRunner"/> runs the attempts.
/// </summary>
internal sealed class PlcSyncCoordinator : IPlcSyncService, IDisposable
{
	private static readonly TimeSpan _disposeWaitTimeout = TimeSpan.FromSeconds(5);

	// Lock order: PlcComparisonState.Gate, then _emissionGate, then _stateLock. Comparison answers call in under Gate.
	// OnNext runs under the gate only, so state getters never wait on a subscriber.
	private readonly Lock _emissionGate = new();

	// Guards _state, its send-now slot and every SyncAttempt; taken by the UI caller, the sync pool task, the S7
	// connection callback and the execution monitor poll.
	private readonly Lock _stateLock = new();
	private readonly BehaviorSubject<PlcSessionSnapshot> _subject = new(PlcSessionSnapshot.InitialState);
	private readonly Subject<IError> _faults = new();
	private readonly ILogger<PlcSyncCoordinator> _logger;
	private readonly PlcSyncAttemptRunner _attemptRunner;
	private readonly PlcSyncState _state;
	private readonly IDisposable _runEndSubscription;

	public PlcSyncCoordinator(
		PlcTransactionExecutor transactionExecutor,
		IS7Connection connection,
		IS7ExecutionStream executionStream,
		ILoggerFactory loggerFactory)
	{
		_logger = loggerFactory.CreateLogger<PlcSyncCoordinator>();
		var executor = new PlcSyncExecutor(
			transactionExecutor,
			connection,
			loggerFactory.CreateLogger<PlcSyncExecutor>());
		_attemptRunner = new PlcSyncAttemptRunner(this, executor, _logger);
		_state = new PlcSyncState(attempt => Task.Run(() => _attemptRunner.RunAsync(attempt)), _logger);
		_runEndSubscription = executionStream.ExecutionState
			.Select(info => info.RecipeActive)
			.DistinctUntilChanged()
			.Skip(1)
			.Where(isActive => !isActive)
			.Subscribe(
				_ => Transition(state => state.OnRunEnded()),
				ex => _logger.LogError(ex, "Execution state stream failed"));
	}

	public bool IsSyncEnabled => UnderStateLock(state => state.IsSyncEnabled);

	public PlcSyncStatus Status => UnderStateLock(state => state.Status);

	public PlcSessionSnapshot Snapshot => UnderStateLock(state => state.Snapshot());

	public bool IsInSync => UnderStateLock(state => state.IsInSync);

	public IObservable<PlcSessionSnapshot> PlcState => _subject;

	public IObservable<IError> Faults => _faults;

	/// <summary>
	/// Ignored while sync is off: the caller checks the flag before it notifies, and a turn-off can land in between.
	/// </summary>
	public void NotifyRecipeChanged(Recipe recipe, bool isValid)
	{
		Transition(state => isValid ? state.NotifyValidRecipe(recipe) : state.NotifyInvalidRecipe());
	}

	public void SetSyncEnabled(bool value)
	{
		Transition(state => state.SetSyncEnabled(value));
	}

	public void EndWritePause(Recipe screenRecipe, bool isValid)
	{
		Transition(state => state.EndWritePause(screenRecipe, isValid));
	}

	public void EndWritePauseInSync()
	{
		Transition(state => state.EndWritePauseInSync());
	}

	/// <summary>
	/// An attempt still in its debounce restarts with no delay; a current write in flight ends first, and the newer
	/// recipe queued behind it follows with no delay. A failure carries <see cref="PlcRecipeMayBeIncomplete"/> when a
	/// write reached the PLC and did not finish.
	/// </summary>
	public async Task<Result> SendNowAsync(Recipe screenRecipe, CancellationToken ct)
	{
		Result? immediate = null;
		Task<Result>? request = null;
		Transition(state =>
		{
			var decision = state.RequestSendNow(screenRecipe);
			immediate = decision.Immediate;
			request = decision.Request;
			return decision.Transition;
		});

		if (immediate is not null || request is null)
		{
			return immediate ?? Result.Fail(new WriteNotAllowedError());
		}

		try
		{
			return await request.WaitAsync(ct);
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested)
		{
			lock (_stateLock)
			{
				_state.DropSendNow(request);
			}

			throw;
		}
	}

	public void UpdateConnectionState(PlcConnectionState state)
	{
		Transition(syncState => syncState.UpdateConnectionState(state));
	}

	public void ResetForDisable()
	{
		Transition(state => state.ResetForDisable());
	}

	public void HandleConnectionLost()
	{
		Transition(state => state.HandleConnectionLost());
	}

	public async Task WaitForPendingSyncAsync(CancellationToken ct = default)
	{
		var taskToWait = UnderStateLock(state => state.Attempts.SyncTask);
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
		if (UnderStateLock(state => state.BeginDispose()) is not (var currentAttempt, var taskToWait))
		{
			return;
		}

		_runEndSubscription.Dispose();
		currentAttempt?.Cancel();
		if (!SyncTaskEndedWithinDisposeBound(taskToWait))
		{
			_logger.LogWarning(
				"Sync attempt did not complete within {Timeout} during disposal; cancelling it",
				_disposeWaitTimeout);
			RetireWriteSource(UnderStateLock(state => state.Attempts.TakeWriteSource()));
		}

		currentAttempt?.Dispose();

		lock (_emissionGate)
		{
			_subject.OnCompleted();
			_subject.Dispose();
			_faults.OnCompleted();
			_faults.Dispose();
		}
	}

	internal Recipe? ConsumePendingRecipe(SyncAttempt attempt)
	{
		return UnderStateLock(state => state.ConsumePendingRecipe(attempt));
	}

	/// <summary>Applies the outcome only while the attempt is current; returns whether it was applied.</summary>
	internal bool ApplyOutcome(SyncAttempt attempt, Func<PlcSyncState, PlcSyncTransition> apply)
	{
		var applied = false;
		Transition(state =>
		{
			if (!state.Attempts.IsCurrent(attempt))
			{
				return default;
			}

			applied = true;
			return apply(state);
		});

		return applied;
	}

	internal void ReleaseWriteSource(SyncAttempt attempt)
	{
		UnderStateLock(state => state.Attempts.ReleaseWriteSource(attempt))?.Dispose();
	}

	internal void EndAttempt(SyncAttempt attempt)
	{
		Transition(state => state.EndAttempt(attempt));
	}

	/// <summary>A cancelled or faulted attempt task counts as ended; only the timeout says it still runs.</summary>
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

	/// <summary>Reads or changes the state without an emission; a disposed state still answers.</summary>
	private T UnderStateLock<T>(Func<PlcSyncState, T> accessLocked)
	{
		lock (_stateLock)
		{
			return accessLocked(_state);
		}
	}

	private void Transition(Func<PlcSyncState, PlcSyncTransition> mutateLocked)
	{
		var result = default(PlcSyncTransition);
		try
		{
			lock (_emissionGate)
			{
				lock (_stateLock)
				{
					if (_state.IsDisposed)
					{
						return;
					}

					result = mutateLocked(_state);
					result = result with
					{
						Snapshot = result.Snapshot is null ? ChangedSnapshotLocked() : _state.Snapshot()
					};
				}

				Emit(result);
			}
		}
		finally
		{
			result.Retired?.Retire();
			RetireWriteSource(result.RetiredWrite);
		}
	}

	private void Emit(PlcSyncTransition result)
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

	/// <summary>A pause or a park that changes without a status change still reaches subscribers.</summary>
	private PlcSessionSnapshot? ChangedSnapshotLocked()
	{
		var snapshot = _state.Snapshot();
		return snapshot == _subject.Value ? null : snapshot;
	}

	private static void RetireWriteSource(CancellationTokenSource? writeSource)
	{
		writeSource?.Cancel();
		writeSource?.Dispose();
	}
}
