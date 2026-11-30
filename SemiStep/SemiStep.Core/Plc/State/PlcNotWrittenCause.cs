namespace SemiStep.Core.Plc.State;

/// <summary>Why sync keeps the screen recipe from the PLC; a write in its debounce or in flight is not a cause.</summary>
public enum PlcNotWrittenCause
{
	None,
	Warnings,
	RunActive
}
