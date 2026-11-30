using FluentResults;

using Microsoft.Extensions.Logging;

using SemiStep.Core.Plc.Sync;
using SemiStep.Core.Recipes;

namespace SemiStep.Core.Plc;

/// <summary>
/// Hands the offered PLC recipe to the UI callback, which takes it through
/// <see cref="PlcLifecycleManager.ApplyRecipeFromPlc"/>. A take offer still in place afterwards was never taken, and
/// nothing else would end the pause, so sync turns off.
/// </summary>
internal sealed class PlcReconnectTake(PlcComparisonState state, PlcSyncSwitch syncSwitch, ILogger logger)
{
	private readonly PlcComparisonState _state = state;
	private readonly PlcSyncSwitch _syncSwitch = syncSwitch;
	private readonly ILogger _logger = logger;
	private Func<Recipe, Task<Result>>? _applyCallback;

	public void RegisterApplyCallback(Func<Recipe, Task<Result>> callback)
	{
		ArgumentNullException.ThrowIfNull(callback);

		if (_applyCallback is not null)
		{
			throw new InvalidOperationException("Reconnect apply callback has already been registered.");
		}

		_applyCallback = callback;
	}

	public async Task<Result> RunAsync(long comparisonId, Recipe plcRecipe)
	{
		var applyResult = await ApplyAsync(plcRecipe);
		EndUntakenOffer(comparisonId, applyResult);

		return applyResult;
	}

	private async Task<Result> ApplyAsync(Recipe plcRecipe)
	{
		if (_applyCallback is not { } callback)
		{
			_logger.LogWarning("Reconnect reconciliation discarded PLC recipe: no apply callback registered.");
			return Result.Fail("No reconnect apply callback is registered");
		}

		Result applyResult;
		try
		{
			applyResult = await callback(plcRecipe);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Reconnect apply callback threw");
			return Result.Fail(new ExceptionalError(ex));
		}

		if (applyResult.IsFailed)
		{
			_logger.LogWarning(
				"PLC recipe analysis errors during reconnect: {Errors}",
				string.Join("; ", applyResult.Errors.Select(e => e.Message)));
		}

		return applyResult;
	}

	private void EndUntakenOffer(long comparisonId, Result applyResult)
	{
		SyncTurnOff? turnOff = null;
		lock (_state.Gate)
		{
			if (_state.TakeOfferLocked(offer => !offer.IsConflict && offer.ComparisonId == comparisonId) is not null)
			{
				var causes = applyResult.IsFailed ? applyResult.Errors : [new Error("The PLC recipe was not taken")];
				turnOff = _state.TurnOffLocked(new PlcRecipeNotLoadedError(causes));
			}
		}

		if (turnOff is { } dueTurnOff)
		{
			_syncSwitch.PostTurnOff(dueTurnOff);
		}
	}
}
