using FluentResults;

using SemiStep.Core.Plc.State;

namespace SemiStep.Core.Plc.Sync;

/// <summary>What one state change emits, and the attempt and write source it retires once the locks are released.</summary>
internal readonly record struct PlcSyncTransition(
	PlcSessionSnapshot? Snapshot,
	IError? Fault,
	SyncAttempt? Retired,
	CancellationTokenSource? RetiredWrite = null);
