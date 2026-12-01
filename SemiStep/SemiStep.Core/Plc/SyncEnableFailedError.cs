using FluentResults;

namespace SemiStep.Core.Plc;

/// <summary>The connect or the protocol handshake threw while sync was turning on; sync stays off.</summary>
public sealed class SyncEnableFailedError(string detail)
	: Error($"Could not turn PLC sync on: {detail}")
{
	public string Detail { get; } = detail;
}
