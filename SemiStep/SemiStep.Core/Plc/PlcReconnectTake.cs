using FluentResults;

using Microsoft.Extensions.Logging;

using SemiStep.Core.Plc.Sync;
using SemiStep.Core.Recipes;

namespace SemiStep.Core.Plc;

/// <summary>
/// Offers the PLC recipe of a reconnect take to the UI, which takes it through
/// <see cref="PlcLifecycleManager.ApplyRecipeFromPlc"/>. With no subscriber, or one that throws, nothing would end the
/// pause, so sync turns off.
/// </summary>
internal sealed class PlcReconnectTake(PlcComparisonState state, PlcSyncSwitch syncSwitch, ILogger logger)
{
	private readonly PlcComparisonState _state = state;
	private readonly PlcSyncSwitch _syncSwitch = syncSwitch;
	private readonly ILogger _logger = logger;

	public event Action<Recipe>? RecipeAvailable;

	/// <summary>
	/// Returns the reason the offer did not reach a subscriber; the answer to a delivered offer logs its outcome.
	/// </summary>
	public Result Offer(long comparisonId, Recipe plcRecipe)
	{
		Result delivery;
		try
		{
			if (RecipeAvailable is not { } handler)
			{
				_logger.LogWarning("Reconnect reconciliation discarded the PLC recipe: nothing subscribes to the take");
				delivery = Result.Fail("Nothing subscribes to the reconnect take");
			}
			else
			{
				handler(plcRecipe);
				return Result.Ok();
			}
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "The reconnect take handler threw");
			delivery = Result.Fail(new ExceptionalError(ex));
		}

		EndUntakenOffer(comparisonId, delivery);
		return delivery;
	}

	private void EndUntakenOffer(long comparisonId, Result delivery)
	{
		SyncTurnOff? turnOff = null;
		lock (_state.Gate)
		{
			if (_state.TakeOfferLocked(offer => !offer.IsConflict && offer.ComparisonId == comparisonId) is not null)
			{
				turnOff = _state.TurnOffLocked(new PlcRecipeNotLoadedError(delivery.Errors));
			}
		}

		if (turnOff is { } dueTurnOff)
		{
			_syncSwitch.PostTurnOff(dueTurnOff);
		}
	}
}
