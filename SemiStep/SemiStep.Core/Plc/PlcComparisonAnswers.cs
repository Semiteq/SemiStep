using FluentResults;

using Microsoft.Extensions.Logging;

using SemiStep.Core.Plc.Sync;
using SemiStep.Core.Recipes;

namespace SemiStep.Core.Plc;

/// <summary>
/// Answers to the offer a comparison made: the conflict answers and the reconnect take. Each runs on the UI thread
/// and counts only while its comparison is current.
/// </summary>
internal sealed class PlcComparisonAnswers(
	RecipeSession session,
	IPlcSyncService syncService,
	PlcComparisonState state,
	PlcSyncSwitch syncSwitch,
	PlcConflictNotifier conflictNotifier,
	ILogger logger)
{
	private readonly RecipeSession _session = session;
	private readonly IPlcSyncService _syncService = syncService;
	private readonly PlcComparisonState _state = state;
	private readonly PlcSyncSwitch _syncSwitch = syncSwitch;
	private readonly PlcConflictNotifier _conflictNotifier = conflictNotifier;
	private readonly ILogger _logger = logger;

	/// <summary>
	/// The comparison saw an empty screen recipe off the UI thread. A screen that has steps or unsaved changes by now
	/// gets the conflict instead of the take.
	/// </summary>
	public Result<bool> ApplyRecipeFromPlc(Recipe recipe)
	{
		PlcRecipeConflict? conflict = null;
		Result<bool> result;
		lock (_state.Gate)
		{
			if (_state.TakeOfferLocked(offer => !offer.IsConflict && ReferenceEquals(offer.PlcRecipe, recipe)) is not
				{ } offer)
			{
				_logger.LogInformation("PLC recipe take ignored: its comparison is stale");
				return Result.Ok(false);
			}

			if (_session.Current.Steps.Count > 0 || _session.IsDirty)
			{
				_state.ConvertTakeToConflictLocked(offer);
				conflict = new PlcRecipeConflict(offer.ComparisonId, _session.Current, recipe);
				result = Result.Ok(false);
			}
			else
			{
				result = TakeLocked(recipe);
			}
		}

		if (conflict is not null)
		{
			_conflictNotifier.Raise(conflict);
		}

		return result;
	}

	/// <summary>Returns whether the session recipe was replaced; an answer to a stale conflict changes nothing.</summary>
	public Result<bool> ResolveConflict(long comparisonId, PlcConflictAnswer answer)
	{
		if (!Enum.IsDefined(answer))
		{
			throw new ArgumentOutOfRangeException(nameof(answer), answer, "Unnamed conflict answer");
		}

		lock (_state.Gate)
		{
			if (_state.TakeOfferLocked(offer => offer.IsConflict && offer.ComparisonId == comparisonId) is not { } offer)
			{
				_logger.LogInformation("PLC conflict answer {Answer} ignored: its comparison is stale", answer);
				return Result.Ok(false);
			}

			switch (answer)
			{
				case PlcConflictAnswer.KeepLocal:
					_syncService.EndWritePause(_session.Current, _session.IsValid);
					return Result.Ok(false);
				case PlcConflictAnswer.TakePlc:
					return TakeLocked(offer.PlcRecipe);
				case PlcConflictAnswer.Dismissed:
				case PlcConflictAnswer.DialogShowFailed:
					_syncSwitch.PostTurnOff(_state.TurnOffLocked(
						new ConflictUnresolvedError(answer == PlcConflictAnswer.DialogShowFailed)));
					return Result.Ok(false);
				default:
					throw new ArgumentOutOfRangeException(nameof(answer), answer, "Unnamed conflict answer");
			}
		}
	}

	/// <summary>The load notifies sync while the pause holds, so ending the pause next drops that recipe.</summary>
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

		_syncService.EndWritePauseWithoutWrite();
		return Result.Ok(true).WithReasons(loadResult.Reasons);
	}
}
