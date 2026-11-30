using Microsoft.Extensions.Logging;

using SemiStep.Core.Plc.Sync;

namespace SemiStep.Core.Plc;

/// <summary>Raises a recipe conflict to the UI, and ends it as a dialog not shown when nobody can answer it.</summary>
internal sealed class PlcConflictNotifier(PlcComparisonState state, PlcSyncSwitch syncSwitch, ILogger logger)
{
	private readonly PlcComparisonState _state = state;
	private readonly PlcSyncSwitch _syncSwitch = syncSwitch;
	private readonly ILogger _logger = logger;

	public event Action<PlcRecipeConflict>? ConflictDetected;

	public bool HasSubscriber => ConflictDetected is not null;

	/// <summary>No subscriber, or one that throws, leaves the conflict without an answer, so sync turns off.</summary>
	public void Raise(PlcRecipeConflict conflict)
	{
		try
		{
			if (ConflictDetected is not { } handler)
			{
				EndUnshownConflict(conflict.ComparisonId);
				return;
			}

			handler(conflict);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "The PLC recipe conflict handler threw");
			EndUnshownConflict(conflict.ComparisonId);
		}
	}

	private void EndUnshownConflict(long comparisonId)
	{
		SyncTurnOff? turnOff = null;
		lock (_state.Gate)
		{
			if (_state.TakeOfferLocked(offer => offer.IsConflict && offer.ComparisonId == comparisonId) is not null)
			{
				turnOff = _state.TurnOffLocked(new ConflictUnresolvedError(dialogShowFailed: true));
			}
		}

		if (turnOff is { } dueTurnOff)
		{
			_syncSwitch.PostTurnOff(dueTurnOff);
		}
	}
}
