namespace SemiStep.UI.ShutdownService;

/// <summary>What the main window does with a close request; every value except Close cancels the request.</summary>
public enum CloseRequestAction
{
	Close,
	BringFrontWindowForward,
	Kept,
	AskUnsavedChanges,
	CheckPlc
}
