namespace SemiStep.Core.Plc;

/// <summary>
/// Every reconciliation produces exactly one of these, including the paths that unwind through an exception.
/// </summary>
internal enum PlcReconciliationOutcome
{
	ProtocolVersionMismatch,
	ProtocolVersionCheckFailed,
	ManagingAreaReadFailed,
	NotCommitted,
	RecipeReadFailed,
	AppliedFromPlc,
	ApplyFromPlcFailed,
	ConflictRaised,
	PlcEmpty,
	Identical,
	TimedOut,
	Faulted,
	Stale,
	Cancelled
}
