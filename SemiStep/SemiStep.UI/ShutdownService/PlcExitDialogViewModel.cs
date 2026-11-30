using System.Globalization;

using SemiStep.UI.Localization;

namespace SemiStep.UI.ShutdownService;

/// <summary>The exit dialog: the reason the PLC lacks the recipe, and whether a write may have left it incomplete.</summary>
internal sealed class PlcExitDialogViewModel(PlcExitReason reason, bool isRecipeMayBeIncomplete)
{
	public PlcExitReason Reason { get; } = reason;

	/// <summary>A write marks the PLC recipe uncommitted before it writes the steps.</summary>
	public bool IsIncompleteWarningVisible { get; } = isRecipeMayBeIncomplete;

	public string Message => string.Format(CultureInfo.InvariantCulture, Resources.PlcExitMessageFormat, ReasonText());

	private string ReasonText()
	{
		return Reason switch
		{
			PlcExitReason.NoLink => Resources.PlcNotWrittenReasonNoLink,
			PlcExitReason.Conflict => Resources.PlcNotWrittenReasonConflict,
			PlcExitReason.Comparing => Resources.PlcNotWrittenReasonComparing,
			PlcExitReason.Warnings => Resources.PlcNotWrittenReasonWarnings,
			PlcExitReason.RunActive => Resources.PlcNotWrittenReasonRunActive,
			PlcExitReason.SendTimedOut => Resources.PlcNotWrittenReasonSendTimedOut,
			_ => Resources.PlcNotWrittenReasonSendFailed
		};
	}
}
