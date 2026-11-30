using FluentResults;

using Microsoft.Extensions.Logging;

using SemiStep.Core.Plc.S7.Protocol;
using SemiStep.Core.Plc.S7.Serialization;
using SemiStep.Core.Plc.Sync;
using SemiStep.Core.Recipes;

namespace SemiStep.Core.Plc;

/// <summary>
/// The reconnect comparison: reads the PLC recipe, compares it with the screen recipe, and ends or keeps the write
/// pause by the outcome. Every exit, exceptions included, ends in one of: write, no write, keep, sync off.
/// </summary>
internal sealed class PlcReconnectComparison(
	RecipeSession session,
	IS7Connection connection,
	IS7Reader reader,
	IPlcSyncService syncService,
	PlcComparisonState state,
	PlcSyncSwitch syncSwitch,
	PlcConflictNotifier conflictNotifier,
	PlcReconnectTake reconnectTake,
	RecipeConverter recipeConverter,
	ILogger logger,
	CancellationToken lifetime)
{
	internal const string StartedMessage =
		"PLC reconciliation started: the connection reported Connected while sync is enabled.";

	private readonly RecipeSession _session = session;
	private readonly IS7Connection _connection = connection;
	private readonly IS7Reader _reader = reader;
	private readonly IPlcSyncService _syncService = syncService;
	private readonly PlcComparisonState _state = state;
	private readonly PlcSyncSwitch _syncSwitch = syncSwitch;
	private readonly PlcConflictNotifier _conflictNotifier = conflictNotifier;
	private readonly PlcReconnectTake _reconnectTake = reconnectTake;
	private readonly RecipeConverter _recipeConverter = recipeConverter;
	private readonly ILogger _logger = logger;
	private readonly PlcReconciliationLog _reconciliationLog = new(logger);
	private readonly CancellationToken _lifetime = lifetime;

	/// <summary>The first comparison of a sync-on period reuses the version read of the enable.</summary>
	public void Start(bool isFirstConnect)
	{
		if (_state.TryBeginComparison(isFromConnectedEvent: !isFirstConnect) is not { } comparisonId)
		{
			return;
		}

		_logger.LogInformation(StartedMessage);
		Launch(() => RunAsync(comparisonId, isVersionChecked: isFirstConnect));
	}

	/// <summary>
	/// Compares again after a conflict waited for an app flow; a stale conflict starts nothing. The link has not
	/// dropped since the conflict, so its version read still holds. The caller is the UI thread, so the comparison
	/// runs on the pool.
	/// </summary>
	public void StartAgain(long conflictComparisonId)
	{
		if (_state.TryBeginComparisonAgain(conflictComparisonId) is not { } comparisonId)
		{
			_logger.LogInformation("PLC comparison again skipped: the waiting conflict went stale");
			return;
		}

		_logger.LogInformation("PLC comparison again: a conflict waited for an app flow");
		Launch(() => Task.Run(() => RunAsync(comparisonId, isVersionChecked: true)));
	}

	private void Launch(Func<Task> run)
	{
		_ = run().ContinueWith(
			t => _logger.LogError(t.Exception, "Unhandled error in reconnect reconciliation"),
			CancellationToken.None,
			TaskContinuationOptions.OnlyOnFaulted,
			TaskScheduler.Default);
	}

	public void OnLinkLost()
	{
		if (_state.LoseLink(_syncService.HandleConnectionLost) is { } failureCapTurnOff)
		{
			_syncSwitch.PostTurnOff(failureCapTurnOff);
		}
	}

	private async Task RunAsync(long comparisonId, bool isVersionChecked)
	{
		try
		{
			_reconciliationLog.Log(await CompareAsync(comparisonId, isVersionChecked));
		}
		catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
		{
			_reconciliationLog.Log(BuildResult(PlcReconciliationOutcome.Cancelled));
		}
		catch (OperationCanceledException ex)
		{
			// Unfiltered: a filter mirroring the one above would leave the exception uncaught when
			// Dispose cancels the lifetime token between the two filter evaluations, and the run
			// would end with a begin line and no outcome line.
			_reconciliationLog.Log(Fail(comparisonId, PlcReconciliationOutcome.TimedOut), ex);
		}
		catch (Exception ex)
		{
			_reconciliationLog.Log(Fail(comparisonId, PlcReconciliationOutcome.Faulted), ex);
		}
	}

	private async Task<PlcReconciliationResult> CompareAsync(long comparisonId, bool isVersionChecked)
	{
		if (!isVersionChecked)
		{
			var versionResult = await _reader.ReadProtocolVersionAsync(_lifetime);
			if (versionResult.IsFailed)
			{
				LogReadFailure("protocol version", versionResult);
				return Fail(comparisonId, PlcReconciliationOutcome.ProtocolVersionCheckFailed);
			}

			if (versionResult.Value != ProtocolConstants.ProtocolVersion)
			{
				return TurnOffOnVersionMismatch(comparisonId, versionResult.Value);
			}
		}

		var managingAreaResult = await _reader.ReadManagingAreaAsync(_lifetime);
		if (managingAreaResult.IsFailed)
		{
			LogReadFailure("managing area", managingAreaResult);
			return Fail(comparisonId, PlcReconciliationOutcome.ManagingAreaReadFailed);
		}

		var committed = managingAreaResult.Value.Committed;
		if (!committed)
		{
			return EndPauseWithWrite(comparisonId, PlcReconciliationOutcome.NotCommitted, null, committed);
		}

		var plcRecipeResult = await _reader.ReadRecipeFromPlcAsync(_lifetime);
		if (plcRecipeResult.IsFailed)
		{
			LogReadFailure("PLC recipe", plcRecipeResult);
			return Fail(comparisonId, PlcReconciliationOutcome.RecipeReadFailed, committed);
		}

		return await ResolveDifferenceAsync(comparisonId, plcRecipeResult.Value, committed);
	}

	private async Task<PlcReconciliationResult> ResolveDifferenceAsync(
		long comparisonId,
		Recipe plcRecipe,
		bool committed)
	{
		// Both fields are read before the decision, and the pair is still not atomic: a UI-thread
		// mutation between the two reads pairs the step count of one recipe with the validity of another.
		var localRecipe = _session.Current;
		var localValid = _session.IsValid;
		var plcStepCount = plcRecipe.Steps.Count;

		if (localRecipe.Steps.Count == 0 && plcStepCount > 0)
		{
			return await TakeOnReconnectAsync(comparisonId, localRecipe, localValid, plcRecipe, committed);
		}

		if (plcStepCount > 0
			&& !PlcRecipeDataComparer.EncodesToSamePlcData(_recipeConverter, localRecipe, plcRecipe, _logger))
		{
			return RaiseConflictOnce(comparisonId, localRecipe, localValid, plcRecipe, committed);
		}

		return EndPauseWithWrite(
			comparisonId,
			plcStepCount == 0 ? PlcReconciliationOutcome.PlcEmpty : PlcReconciliationOutcome.Identical,
			plcStepCount,
			committed);
	}

	/// <summary>
	/// The UI thread can replace the session recipe at any moment, so the result names the recipe handed to the
	/// sync service, read under the same lock that ends the pause.
	/// </summary>
	private PlcReconciliationResult EndPauseWithWrite(
		long comparisonId,
		PlcReconciliationOutcome outcome,
		int? plcStepCount,
		bool committed)
	{
		lock (_state.Gate)
		{
			if (!_state.TryDecideLocked(comparisonId))
			{
				return BuildResult(PlcReconciliationOutcome.Stale, plcStepCount, committed);
			}

			var localRecipe = _session.Current;
			var localValid = _session.IsValid;
			_syncService.EndWritePause(localRecipe, localValid);

			return BuildResult(outcome, localRecipe, localValid, plcStepCount, committed);
		}
	}

	private PlcReconciliationResult RaiseConflictOnce(
		long comparisonId,
		Recipe localRecipe,
		bool localValid,
		Recipe plcRecipe,
		bool committed)
	{
		var plcStepCount = plcRecipe.Steps.Count;
		lock (_state.Gate)
		{
			if (!_state.TryDecideLocked(comparisonId))
			{
				return BuildResult(PlcReconciliationOutcome.Stale, plcStepCount, committed);
			}

			_state.OfferLocked(new PlcRecipeOffer(comparisonId, plcRecipe, IsConflict: true));
		}

		_conflictNotifier.Raise(new PlcRecipeConflict(comparisonId, localRecipe, plcRecipe));

		return BuildResult(PlcReconciliationOutcome.ConflictRaised, localRecipe, localValid, plcStepCount, committed);
	}

	private async Task<PlcReconciliationResult> TakeOnReconnectAsync(
		long comparisonId,
		Recipe localRecipe,
		bool localValid,
		Recipe plcRecipe,
		bool committed)
	{
		var plcStepCount = plcRecipe.Steps.Count;
		lock (_state.Gate)
		{
			if (!_state.TryDecideLocked(comparisonId))
			{
				return BuildResult(PlcReconciliationOutcome.Stale, plcStepCount, committed);
			}

			_state.OfferLocked(new PlcRecipeOffer(comparisonId, plcRecipe, IsConflict: false));
		}

		var applyResult = await _reconnectTake.RunAsync(comparisonId, plcRecipe);

		// The snapshot, not the session: a successful apply has already replaced the session recipe
		// with the PLC one, and logging that would report the PLC recipe as the local side.
		var outcome = _state.WasTakeConvertedToConflict(comparisonId)
			? PlcReconciliationOutcome.ConflictRaised
			: applyResult.IsSuccess
			? PlcReconciliationOutcome.AppliedFromPlc
			: PlcReconciliationOutcome.ApplyFromPlcFailed;

		return BuildResult(
			outcome,
			localRecipe,
			localValid,
			plcStepCount,
			committed);
	}

	/// <summary>The reconnect loop must not wait on the disconnect, so the turn-off is posted.</summary>
	private PlcReconciliationResult TurnOffOnVersionMismatch(long comparisonId, int actualVersion)
	{
		_logger.LogWarning(
			"Aborting reconnect reconciliation: the PLC reports protocol version {Actual}, expected {Expected}",
			actualVersion,
			ProtocolConstants.ProtocolVersion);

		SyncTurnOff turnOff;
		lock (_state.Gate)
		{
			if (!_state.TryDecideLocked(comparisonId))
			{
				return BuildResult(PlcReconciliationOutcome.Stale);
			}

			turnOff = _state.TurnOffLocked(
				new ProtocolVersionMismatchError(ProtocolConstants.ProtocolVersion, actualVersion));
		}

		_syncSwitch.PostTurnOff(turnOff);
		return BuildResult(PlcReconciliationOutcome.ProtocolVersionMismatch);
	}

	/// <summary>
	/// The pause holds. A current failure declares link loss, so the reconnect loop compares again; the last one
	/// allowed turns sync off instead.
	/// </summary>
	private PlcReconciliationResult Fail(long comparisonId, PlcReconciliationOutcome outcome, bool? committed = null)
	{
		if (!_state.TryFail(comparisonId, out var failureCapTurnOff))
		{
			return BuildResult(PlcReconciliationOutcome.Stale, null, committed);
		}

		if (failureCapTurnOff is { } turnOff)
		{
			_syncSwitch.PostTurnOff(turnOff);
		}
		else
		{
			_connection.DeclareLinkLost();
		}

		return BuildResult(outcome, null, committed);
	}

	private void LogReadFailure(string subject, IResultBase result)
	{
		_logger.LogWarning(
			"Could not read the {Subject} during reconnect reconciliation: {Errors}",
			subject,
			string.Join("; ", result.Errors.Select(e => e.Message)));
	}

	private PlcReconciliationResult BuildResult(
		PlcReconciliationOutcome outcome,
		int? plcStepCount = null,
		bool? committed = null)
	{
		return BuildResult(outcome, _session.Current, _session.IsValid, plcStepCount, committed);
	}

	private PlcReconciliationResult BuildResult(
		PlcReconciliationOutcome outcome,
		Recipe localRecipe,
		bool localValid,
		int? plcStepCount,
		bool? committed)
	{
		return PlcReconciliationLog.BuildResult(
			outcome,
			localRecipe,
			localValid,
			plcStepCount,
			committed,
			_conflictNotifier.HasSubscriber);
	}
}
