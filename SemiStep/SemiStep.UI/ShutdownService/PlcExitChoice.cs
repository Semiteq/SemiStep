namespace SemiStep.UI.ShutdownService;

// Cancel must stay first: the title bar X and Alt+F4 make ShowDialog<PlcExitChoice> return default, which must
// keep the window open.
public enum PlcExitChoice
{
	Cancel,
	CloseWithoutWrite
}
