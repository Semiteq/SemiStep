namespace SemiStep.UI.Plc;

/// <summary>How the conflict dialog closed. The default is closing without a choice.</summary>
internal enum PlcConflictChoice
{
	Closed,
	KeepLocal,
	LoadFromPlc,

	/// <summary>The app closed the dialog: a link drop made its conflict stale.</summary>
	LinkLost
}
