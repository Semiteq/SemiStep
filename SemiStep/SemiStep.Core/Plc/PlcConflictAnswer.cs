namespace SemiStep.Core.Plc;

/// <summary>
/// The operator's answer to a recipe conflict, or the reason none came. Taking the PLC recipe is
/// <see cref="PlcLifecycleManager.TakeConflictRecipe"/>, which reads the PLC again first.
/// </summary>
public enum PlcConflictAnswer
{
	KeepLocal,
	Dismissed,
	DialogShowFailed
}
