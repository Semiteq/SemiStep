namespace SemiStep.Core.Plc.State;

/// <summary>The link, the write status, the write pause and the cause that keeps the screen recipe from the PLC.</summary>
public sealed record PlcSessionSnapshot(
	PlcConnectionState ConnectionState,
	PlcSyncStatus SyncStatus,
	bool IsSyncEnabled,
	bool IsWritePaused = false,
	PlcNotWrittenCause NotWrittenCause = PlcNotWrittenCause.None)
{
	public static readonly PlcSessionSnapshot InitialState =
		new(PlcConnectionState.Disconnected, PlcSyncStatus.Idle, false);
}
