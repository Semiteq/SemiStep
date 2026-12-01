using FluentResults;

using Microsoft.Extensions.Logging;

using SemiStep.Core.Plc.S7.Protocol;
using SemiStep.Core.Plc.State;
using SemiStep.Core.Recipes;

namespace SemiStep.Core.Plc.Sync;

/// <summary>
/// The sync state machine: status, debounce, pending recipe, attempts and the write pause. Every member expects the
/// caller to hold the coordinator state lock; a transition returns what to emit and retire after it.
/// </summary>
// Logs under the coordinator category, the log source docs/readme.md quotes.
internal sealed class PlcSyncState(Func<SyncAttempt, Task> launchAttempt, ILogger<PlcSyncCoordinator> logger)
{
	private static readonly TimeSpan _debounceDelay = TimeSpan.FromSeconds(1);

	private readonly SendNowSlot _sendNow = new();

	// Guarded by the coordinator state lock, like every property with a private setter; written from the UI caller,
	// the sync pool task, the S7 connection callback and the execution monitor poll.
	private PlcConnectionState _connectionState = PlcConnectionState.Disconnected;
	private Recipe? _pendingRecipe;
	private bool _isLatestRecipeValid = true;
	private bool _isParkedUntilRunEnd;
	private bool _isWritePaused;
	private bool _hasRecipeSincePauseStart;
	private bool _isConfirmedCurrent;
	private long _recipeVersion;

	public bool IsSyncEnabled { get; private set; }

	public PlcSyncStatus Status { get; private set; } = PlcSyncStatus.Idle;

	public bool IsInSync => IsSyncEnabled && !_isWritePaused && _isConfirmedCurrent;

	public bool IsDisposed { get; private set; }

	public SyncAttemptSlots Attempts { get; } = new(launchAttempt);

	private bool HasWritablePending => _pendingRecipe is not null && !_isWritePaused;

	public PlcSyncTransition NotifyInvalidRecipe()
	{
		if (!IsSyncEnabled)
		{
			return default;
		}

		_pendingRecipe = null;
		_isLatestRecipeValid = false;
		_hasRecipeSincePauseStart = true;
		EndConfirmation();
		return new PlcSyncTransition(SetStatus(PlcSyncStatus.OutOfSync), null, null);
	}

	public PlcSyncTransition NotifyValidRecipe(Recipe recipe)
	{
		if (!IsSyncEnabled)
		{
			return default;
		}

		EndConfirmation();
		_pendingRecipe = recipe;
		_isLatestRecipeValid = true;
		_hasRecipeSincePauseStart = true;
		if (_isWritePaused)
		{
			logger.LogDebug("Write pause holds, keeping the new recipe");
			return default;
		}

		if (!Attempts.IsRunning)
		{
			return Debounce();
		}

		logger.LogDebug("Sync in progress, queueing new recipe");
		return default;
	}

	/// <summary>Sync on starts a write pause; only a comparison outcome ends it.</summary>
	public PlcSyncTransition SetSyncEnabled(bool value)
	{
		IsSyncEnabled = value;
		var retired = value ? BeginWritePause() : null;
		_isWritePaused = value;
		return new PlcSyncTransition(Snapshot(), null, retired);
	}

	public PlcSyncTransition EndWritePause(Recipe screenRecipe, bool isValid)
	{
		var isNotifiedDuringPause = _isWritePaused && _hasRecipeSincePauseStart;
		_isWritePaused = false;
		if (!isNotifiedDuringPause)
		{
			_pendingRecipe = isValid ? screenRecipe : null;
			_isLatestRecipeValid = isValid;
		}

		var snapshot = _isLatestRecipeValid ? null : SetStatus(PlcSyncStatus.OutOfSync);
		var retired = _pendingRecipe is not null && !Attempts.IsRunning ? Debounce().Retired : null;
		return new PlcSyncTransition(snapshot, null, retired);
	}

	/// <summary>The PLC holds the screen recipe, warnings included, so nothing is left unwritten.</summary>
	public PlcSyncTransition EndWritePauseInSync()
	{
		_isWritePaused = false;
		_pendingRecipe = null;
		_isLatestRecipeValid = true;
		_isConfirmedCurrent = true;
		return new PlcSyncTransition(SetStatus(PlcSyncStatus.Synced), null, null);
	}

	/// <summary>Gives either the immediate answer or the request a write answers later.</summary>
	public (PlcSyncTransition Transition, Result? Immediate, Task<Result>? Request) RequestSendNow(Recipe screenRecipe)
	{
		if (IsInSync)
		{
			return (default, Result.Ok(), null);
		}

		if (!IsSyncEnabled || _isWritePaused || !_isLatestRecipeValid)
		{
			return (default, Result.Fail(new WriteNotAllowedError()), null);
		}

		var request = _sendNow.Join(isWriteInFlight: Attempts.IsWriting);
		if (Attempts.IsCurrentPastDebounce)
		{
			return (default, null, request);
		}

		_pendingRecipe ??= screenRecipe;
		return (Debounce(), null, request);
	}

	public void DropSendNow(Task<Result> request)
	{
		_sendNow.Drop(request);
	}

	public PlcSyncTransition UpdateConnectionState(PlcConnectionState state)
	{
		_connectionState = state;
		return new PlcSyncTransition(Snapshot(), null, null);
	}

	public PlcSyncTransition ResetForDisable()
	{
		_sendNow.Fail(new WriteNotAllowedError());
		return new PlcSyncTransition(SetStatus(PlcSyncStatus.Idle), null, CancelAttempt());
	}

	public PlcSyncTransition HandleConnectionLost()
	{
		var snapshot = Status == PlcSyncStatus.Syncing ? SetStatus(PlcSyncStatus.Failed) : null;
		var fault = new ConnectionLostError();
		_sendNow.Fail(fault);
		return new PlcSyncTransition(snapshot, fault, BeginWritePause(), Attempts.TakeWriteSource());
	}

	/// <summary>Bypasses the transition, so it keeps its own disposed check.</summary>
	public Recipe? ConsumePendingRecipe(SyncAttempt attempt)
	{
		if (IsDisposed || !Attempts.IsCurrent(attempt))
		{
			return null;
		}

		var recipe = _pendingRecipe;
		_pendingRecipe = null;
		attempt.ConsumeRecipe(_recipeVersion);
		return recipe;
	}

	public PlcSyncTransition BeginWrite(SyncAttempt attempt)
	{
		Attempts.BeginWrite(attempt);
		_sendNow.MarkWriteStarted();
		return new PlcSyncTransition(SetStatus(PlcSyncStatus.Syncing), null, null);
	}

	public PlcSyncTransition ReportNotConnected()
	{
		_sendNow.Fail(new NotConnectedError());
		return default;
	}

	/// <summary>
	/// The PLC holds the current recipe only if no edit or pause came after the attempt took its recipe. A send-now
	/// with nothing newer queued ends here either way.
	/// </summary>
	public PlcSyncTransition CompleteWrite(SyncAttempt attempt)
	{
		var snapshot = SetStatus(PlcSyncStatus.Synced);
		_isConfirmedCurrent = attempt.RecipeVersion == _recipeVersion && _pendingRecipe is null && _isLatestRecipeValid;
		_sendNow.MarkWriteFinished();
		if (IsInSync)
		{
			_sendNow.Complete(Result.Ok());
		}
		else if (_pendingRecipe is null)
		{
			_sendNow.Fail(new WriteNotAllowedError());
		}

		if (!HasWritablePending)
		{
			Attempts.EndCurrentRun();
			return new PlcSyncTransition(snapshot, null, null);
		}

		logger.LogDebug("Changes occurred during sync, starting new debounce");
		return Debounce() with { Snapshot = snapshot };
	}

	public PlcSyncTransition Fail(IError fault)
	{
		Attempts.EndCurrentRun();
		_sendNow.Fail(fault);
		return new PlcSyncTransition(SetStatus(PlcSyncStatus.Failed), fault, null);
	}

	/// <summary>Keeps the newest valid recipe for the run end, or retries at once if the run already ended.</summary>
	public PlcSyncTransition ParkUntilRunEnd(SyncAttempt attempt, Recipe recipeToSync, RecipeActiveError recipeActive)
	{
		Attempts.EndCurrentRun();
		_sendNow.Fail(recipeActive);
		if (_isLatestRecipeValid)
		{
			_pendingRecipe ??= recipeToSync;
		}

		if (attempt.HasRunEnded && HasWritablePending)
		{
			return Debounce() with { Fault = recipeActive };
		}

		_isParkedUntilRunEnd = true;
		return new PlcSyncTransition(null, recipeActive, null);
	}

	/// <summary>Writes the recipe a run parked; the pre-check still decides whether the PLC takes it.</summary>
	public PlcSyncTransition OnRunEnded()
	{
		return Attempts.TryMarkRunEnded() || !_isParkedUntilRunEnd ? default : DebounceIfPending();
	}

	public PlcSyncTransition EndAttempt(SyncAttempt attempt)
	{
		return Attempts.TryEndRun(attempt) ? DebounceIfPending() : default;
	}

	/// <summary>Fails a waiting send-now and hands over the attempt and the task the dispose waits for.</summary>
	public (SyncAttempt? Current, Task? SyncTask)? BeginDispose()
	{
		if (IsDisposed)
		{
			return null;
		}

		IsDisposed = true;
		_sendNow.Fail(new WriteNotAllowedError());
		return Attempts.Detach();
	}

	public PlcSessionSnapshot Snapshot()
	{
		return new PlcSessionSnapshot(_connectionState, Status, IsSyncEnabled, _isWritePaused, NotWrittenCause());
	}

	/// <summary>Drops a debounced write; the caller decides whether to cancel the token of a write in flight.</summary>
	private SyncAttempt? BeginWritePause()
	{
		_isWritePaused = true;
		_hasRecipeSincePauseStart = false;
		EndConfirmation();

		return CancelAttempt();
	}

	/// <summary>An edit or a pause makes every earlier confirmation describe an older recipe.</summary>
	private void EndConfirmation()
	{
		_recipeVersion++;
		_isConfirmedCurrent = false;
	}

	private PlcSyncTransition DebounceIfPending()
	{
		return HasWritablePending ? Debounce() : default;
	}

	private PlcSyncTransition Debounce()
	{
		_isParkedUntilRunEnd = false;
		return new PlcSyncTransition(null, null, Attempts.Start(_sendNow.IsWaiting ? TimeSpan.Zero : _debounceDelay));
	}

	private SyncAttempt? CancelAttempt()
	{
		_pendingRecipe = null;
		_isParkedUntilRunEnd = false;
		return Attempts.RetireCurrent();
	}

	private PlcSessionSnapshot? SetStatus(PlcSyncStatus status)
	{
		if (Status == status)
		{
			return null;
		}

		Status = status;
		return Snapshot();
	}

	/// <summary>The status cannot tell: a write that started before the invalid edit still ends Synced.</summary>
	private PlcNotWrittenCause NotWrittenCause()
	{
		if (!_isLatestRecipeValid)
		{
			return PlcNotWrittenCause.Warnings;
		}

		return _isParkedUntilRunEnd && _pendingRecipe is not null
			? PlcNotWrittenCause.RunActive
			: PlcNotWrittenCause.None;
	}
}
