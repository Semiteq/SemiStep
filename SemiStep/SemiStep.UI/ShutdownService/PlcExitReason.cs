namespace SemiStep.UI.ShutdownService;

/// <summary>Why the PLC did not get the screen recipe at exit, in precedence order: the first that holds wins.</summary>
public enum PlcExitReason
{
	NoLink,
	Conflict,
	Comparing,
	Warnings,
	RunActive,
	SendTimedOut,
	SendFailed
}
