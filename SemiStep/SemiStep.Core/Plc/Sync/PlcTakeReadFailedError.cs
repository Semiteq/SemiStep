using FluentResults;

namespace SemiStep.Core.Plc.Sync;

/// <summary>The read of the PLC recipe for a conflict take failed or passed its bound; nothing was taken.</summary>
public sealed class PlcTakeReadFailedError(bool isLinkLossDeclared) : Error("Could not read the recipe from the PLC.")
{
	/// <summary>The conflict was still current, so the failed read declared link loss and a link-loss fault follows.</summary>
	public bool IsLinkLossDeclared { get; } = isLinkLossDeclared;
}
