using FluentResults;

namespace SemiStep.Core.Plc.Sync;

/// <summary>Sync turned off: three recipe comparisons in a row failed to read the PLC in one sync-on period.</summary>
public sealed class ComparisonReadsFailedError()
	: Error("Could not read the recipe from the PLC. Sync is turned off.")
{
}
