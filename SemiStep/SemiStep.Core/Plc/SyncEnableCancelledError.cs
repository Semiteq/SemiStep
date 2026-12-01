using FluentResults;

namespace SemiStep.Core.Plc;

/// <summary>The app shut down while sync was turning on; sync stays off.</summary>
public sealed class SyncEnableCancelledError()
	: Error("PLC sync enable cancelled")
{
}
