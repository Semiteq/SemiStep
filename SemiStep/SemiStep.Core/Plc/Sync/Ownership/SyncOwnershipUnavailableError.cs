using FluentResults;

namespace SemiStep.Core.Plc.Sync.Ownership;

/// <summary>The sync lock file could not be opened, so ownership is refused.</summary>
public sealed class SyncOwnershipUnavailableError()
	: Error("PLC sync is owned by another instance or the lock is unavailable.")
{
}
