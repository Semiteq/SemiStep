using FluentResults;

namespace SemiStep.Core.Plc.Sync.Ownership;

/// <summary>Another instance holds the sync lock and its owner record cannot be read.</summary>
public sealed class OwnedByUnknownInstanceError()
	: Error("PLC sync is owned by another instance.")
{
}
