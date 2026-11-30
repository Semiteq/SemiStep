using FluentResults;

namespace SemiStep.Core.Plc.Sync;

/// <summary>Sync turned off: the recipe conflict dialog closed without a choice, or could not be shown.</summary>
public sealed class ConflictUnresolvedError(bool dialogShowFailed)
	: Error(
		dialogShowFailed
			? "Failed to show PLC conflict dialog. Sync is turned off: the recipe conflict is not resolved."
			: "Sync is turned off: the recipe conflict is not resolved.")
{
	public bool DialogShowFailed { get; } = dialogShowFailed;
}
