namespace SemiStep.Core.Plc;

/// <summary>The operator's answer to a recipe conflict, or the reason none came.</summary>
public enum PlcConflictAnswer
{
	KeepLocal,
	TakePlc,
	Dismissed,
	DialogShowFailed
}
