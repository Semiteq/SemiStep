using FluentResults;

using Microsoft.Extensions.Logging;

using SemiStep.Core.Plc.S7.Serialization;
using SemiStep.Core.Plc.Sync;
using SemiStep.Core.Recipes;

namespace SemiStep.Core.Plc;

/// <summary>
/// Answers to the offer a comparison made: the conflict answers, the conflict take and the reconnect take. Each
/// decision runs on the UI thread and counts only while its comparison is current. Both takes load through
/// <see cref="TakeLocked"/>, the one place that replaces the session recipe from the PLC.
/// </summary>
internal sealed class PlcComparisonAnswers(
	RecipeSession session,
	IS7Connection connection,
	IS7Reader reader,
	IPlcSyncService syncService,
	PlcComparisonState state,
	PlcSyncSwitch syncSwitch,
	PlcConflictNotifier conflictNotifier,
	RecipeConverter recipeConverter,
	ILogger logger)
{
	private readonly RecipeSession _session = session;
	private readonly IS7Connection _connection = connection;
	private readonly IS7Reader _reader = reader;
	private readonly IPlcSyncService _syncService = syncService;
	private readonly PlcComparisonState _state = state;
	private readonly PlcSyncSwitch _syncSwitch = syncSwitch;
	private readonly PlcConflictNotifier _conflictNotifier = conflictNotifier;
	private readonly RecipeConverter _recipeConverter = recipeConverter;
	private readonly ILogger _logger = logger;
	private readonly PlcReconciliationLog _reconciliationLog = new(logger);

	/// <summary>
	/// The comparison saw an empty screen recipe off the UI thread. A screen that has steps or unsaved changes by now,
	/// or an app flow in progress, gets the conflict instead of the take. Writes the outcome line of the comparison
	/// that offered the take.
	/// </summary>
	public Result<bool> ApplyRecipeFromPlc(Recipe recipe, bool isAppFlowRunning)
	{
		PlcRecipeConflict? conflict = null;
		Result<bool> result;
		PlcReconciliationOutcome outcome;
		RecipeRevision local;
		lock (_state.Gate)
		{
			local = _session.Revision;
			var screen = local.Recipe;
			if (_state.TakeOfferLocked(offer => !offer.IsConflict && ReferenceEquals(offer.PlcRecipe, recipe)) is not
				{ } offer)
			{
				result = Result.Ok(false);
				outcome = PlcReconciliationOutcome.Stale;
			}
			else if (isAppFlowRunning || screen.Steps.Count > 0 || _session.IsUnsaved(screen))
			{
				_state.ConvertTakeToConflictLocked(offer);
				conflict = new PlcRecipeConflict(offer.ComparisonId, screen, recipe);
				result = Result.Ok(false);
				outcome = PlcReconciliationOutcome.ConflictRaised;
			}
			else
			{
				result = TakeLocked(recipe);
				outcome = result.IsSuccess
					? PlcReconciliationOutcome.AppliedFromPlc
					: PlcReconciliationOutcome.ApplyFromPlcFailed;
			}
		}

		if (conflict is not null)
		{
			_conflictNotifier.Raise(conflict);
		}

		LogTakeOutcome(outcome, local, recipe);
		return result;
	}

	/// <summary>
	/// The UI failed before it took the offered recipe: ends the take offer and turns sync off, so the pause does not
	/// hold with nothing on screen. An offer already answered or stale changes nothing.
	/// </summary>
	public void AbandonReconnectTake(Recipe recipe, IError cause)
	{
		SyncTurnOff? turnOff = null;
		RecipeRevision local;
		lock (_state.Gate)
		{
			local = _session.Revision;
			if (_state.TakeOfferLocked(offer => !offer.IsConflict && ReferenceEquals(offer.PlcRecipe, recipe)) is not
				null)
			{
				turnOff = _state.TurnOffLocked(new PlcRecipeNotLoadedError([cause]));
			}
		}

		if (turnOff is { } dueTurnOff)
		{
			_syncSwitch.PostTurnOff(dueTurnOff);
			LogTakeOutcome(PlcReconciliationOutcome.ApplyFromPlcFailed, local, recipe);
		}
	}

	/// <summary>An answer to a stale conflict changes nothing.</summary>
	public void ResolveConflict(long comparisonId, PlcConflictAnswer answer)
	{
		if (!Enum.IsDefined(answer))
		{
			throw new ArgumentOutOfRangeException(nameof(answer), answer, "Unnamed conflict answer");
		}

		lock (_state.Gate)
		{
			if (_state.TakeOfferLocked(offer => offer.IsConflict && offer.ComparisonId == comparisonId) is null)
			{
				_logger.LogInformation("PLC conflict answer {Answer} ignored: its comparison is stale", answer);
				return;
			}

			if (answer == PlcConflictAnswer.KeepLocal)
			{
				var local = _session.Revision;
				_syncService.EndWritePause(local.Recipe, local.IsValid);
				return;
			}

			_syncSwitch.PostTurnOff(_state.TurnOffLocked(
				new ConflictUnresolvedError(answer == PlcConflictAnswer.DialogShowFailed)));
		}
	}

	/// <summary>
	/// Reads the PLC recipe again for a conflict take and decides nothing. A recipe that is not committed reads as
	/// empty; a failure or a throw reads as a failed result.
	/// </summary>
	public async Task<Result<Recipe>> ReadForTakeAsync(CancellationToken ct)
	{
		try
		{
			var managingArea = await _reader.ReadManagingAreaAsync(ct);
			if (managingArea.IsFailed)
			{
				return managingArea.ToResult<Recipe>();
			}

			return managingArea.Value.Committed ? await _reader.ReadRecipeFromPlcAsync(ct) : Result.Ok(Recipe.Empty);
		}
		catch (OperationCanceledException ex)
		{
			_logger.LogInformation("Reading the PLC recipe for the conflict take was cancelled");
			return Result.Fail<Recipe>(new ExceptionalError(ex));
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "Reading the PLC recipe for the conflict take threw");
			return Result.Fail<Recipe>(new ExceptionalError(ex));
		}
	}

	/// <summary>False once a link drop, a newer comparison or sync off made the conflict stale, or it ended.</summary>
	public bool IsConflictCurrent(long comparisonId)
	{
		lock (_state.Gate)
		{
			return _state.HasOfferLocked(offer => offer.IsConflict && offer.ComparisonId == comparisonId);
		}
	}

	/// <summary>
	/// Ends the conflict with the recipe <see cref="ReadForTakeAsync"/> returned, unless the screen changed since the
	/// operator agreed to drop <paramref name="screenRecipe"/>. A failed read fails, also for a stale conflict.
	/// </summary>
	public Result<PlcTakeOutcome> TakeConflictRecipe(long comparisonId, Recipe screenRecipe, Result<Recipe> read)
	{
		bool isLinkLossDue;
		Result<PlcTakeOutcome> result;
		lock (_state.Gate)
		{
			result = DecideTakeLocked(comparisonId, screenRecipe, read, out isLinkLossDue);
		}

		if (isLinkLossDue)
		{
			_connection.DeclareLinkLost();
		}

		return result;
	}

	private Result<PlcTakeOutcome> DecideTakeLocked(
		long comparisonId,
		Recipe screenRecipe,
		Result<Recipe> read,
		out bool isLinkLossDue)
	{
		isLinkLossDue = false;
		bool IsThisConflict(PlcRecipeOffer offer)
		{
			return offer.IsConflict && offer.ComparisonId == comparisonId;
		}

		if (!_state.HasOfferLocked(IsThisConflict))
		{
			_logger.LogInformation("PLC conflict take ignored: its comparison is stale");
			return read.IsFailed ? ReadFailed(read, isLinkLossDeclared: false) : Result.Ok(PlcTakeOutcome.NotReplaced);
		}

		if (read.IsFailed)
		{
			_state.TakeOfferLocked(IsThisConflict);
			isLinkLossDue = true;
			return ReadFailed(read, isLinkLossDeclared: true);
		}

		var plcRecipe = read.Value;
		var local = _session.Revision;
		if (plcRecipe.Steps.Count == 0)
		{
			_state.TakeOfferLocked(IsThisConflict);
			_syncService.EndWritePause(local.Recipe, local.IsValid);
			return Result.Ok(PlcTakeOutcome.NotReplaced).WithSuccess(new PlcRecipeAbsentWarning());
		}

		if (PlcRecipeDataComparer.EncodesToSamePlcData(_recipeConverter, local.Recipe, plcRecipe, _logger))
		{
			_state.TakeOfferLocked(IsThisConflict);
			_syncService.EndWritePauseInSync();
			return Result.Ok(PlcTakeOutcome.NotReplaced);
		}

		if (!ReferenceEquals(local.Recipe, screenRecipe))
		{
			return Result.Ok(PlcTakeOutcome.ScreenChanged);
		}

		_state.TakeOfferLocked(IsThisConflict);
		var takeResult = TakeLocked(plcRecipe);
		return takeResult.IsFailed
			? takeResult.ToResult<PlcTakeOutcome>()
			: Result.Ok(PlcTakeOutcome.Replaced).WithReasons(takeResult.Reasons);
	}

	/// <summary>
	/// The local side is the revision before the take: after a take the session holds the PLC recipe. A take offer is
	/// made only for a committed PLC recipe.
	/// </summary>
	private void LogTakeOutcome(PlcReconciliationOutcome outcome, RecipeRevision local, Recipe plcRecipe)
	{
		_reconciliationLog.Log(PlcReconciliationLog.BuildResult(
			outcome,
			local.Recipe,
			local.IsValid,
			plcRecipe.Steps.Count,
			committed: true,
			_conflictNotifier.HasSubscriber));
	}

	private Result<PlcTakeOutcome> ReadFailed(Result<Recipe> read, bool isLinkLossDeclared)
	{
		_logger.LogWarning(
			"Could not read the PLC recipe for the conflict take: {Errors}",
			string.Join("; ", read.Errors.Select(e => e.Message)));
		return Result.Fail<PlcTakeOutcome>(new PlcTakeReadFailedError(isLinkLossDeclared).CausedBy(read.Errors));
	}

	/// <summary>
	/// The load notifies sync while the pause holds, so ending the pause next drops that recipe; the PLC holds the
	/// screen recipe then.
	/// </summary>
	private Result<bool> TakeLocked(Recipe plcRecipe)
	{
		Result loadResult;
		try
		{
			loadResult = _session.LoadAsCurrentValidated(plcRecipe);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Taking the PLC recipe threw");
			loadResult = Result.Fail(new ExceptionalError(ex));
		}

		if (loadResult.IsFailed)
		{
			_syncSwitch.PostTurnOff(_state.TurnOffLocked(new PlcRecipeNotLoadedError(loadResult.Errors)));
			return Result.Fail<bool>(loadResult.Errors);
		}

		_syncService.EndWritePauseInSync();
		return Result.Ok(true).WithReasons(loadResult.Reasons);
	}
}
