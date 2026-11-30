namespace SemiStep.Core.Plc;

/// <summary>How a take of the conflict's PLC recipe ended.</summary>
public enum PlcTakeOutcome
{
	/// <summary>The PLC recipe replaced the screen recipe.</summary>
	Replaced,

	/// <summary>The conflict ended, or was already stale, and the screen recipe stayed.</summary>
	NotReplaced,

	/// <summary>The screen recipe changed after the operator chose; the offer stays for a new answer.</summary>
	ScreenChanged
}
