using FluentResults;

namespace SemiStep.Core.Plc.Sync;

/// <summary>
/// Tags a failed send-now whose write reached the PLC and did not finish: a write marks the PLC recipe uncommitted
/// before it writes the steps.
/// </summary>
public sealed class PlcRecipeMayBeIncomplete : IReason
{
	public string Message => "The PLC recipe may be incomplete";

	public Dictionary<string, object> Metadata { get; } = [];
}
