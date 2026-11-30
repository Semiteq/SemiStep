using FluentResults;

using SemiStep.Core.Plc.State;
using SemiStep.Core.Recipes;

namespace SemiStep.Core.Plc;

public interface IPlcSyncService
{
	void NotifyRecipeChanged(Recipe recipe, bool isValid);

	void ResetForDisable();

	void HandleConnectionLost();

	/// <summary>
	/// Ends the write pause and writes the newest recipe notified during it, or <paramref name="screenRecipe"/> if none was.
	/// </summary>
	void EndWritePause(Recipe screenRecipe, bool isValid);

	/// <summary>Ends the write pause and drops the recipe notified during it: the PLC already holds the screen recipe.</summary>
	void EndWritePauseWithoutWrite();

	/// <summary>The PLC holds the screen recipe: sets the status to Synced, which clears the latch of a failed write.</summary>
	void ConfirmInSync();

	/// <summary>
	/// Completes when the attempt in flight at the call has ended; throws when <paramref name="ct"/> cancels first.
	/// </summary>
	Task WaitForPendingSyncAsync(CancellationToken ct = default);

	void SetSyncEnabled(bool value);

	void UpdateConnectionState(PlcConnectionState state);

	bool IsSyncEnabled { get; }

	PlcSyncStatus Status { get; }

	PlcSessionSnapshot Snapshot { get; }

	IObservable<PlcSessionSnapshot> PlcState { get; }

	IObservable<IError> Faults { get; }
}
