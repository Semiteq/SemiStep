using SemiStep.Core.Plc.State;

namespace SemiStep.UI.RecipeGrid;

/// <summary>
/// The grid's run state, which <see cref="RecipeRunStateHolder"/> derives. See docs/architecture/recipe-grid-surface.md.
/// </summary>
/// <param name="RunningLine">The PLC line while a run is active, null otherwise; it may lie outside the rows.</param>
/// <param name="StopLine">The step a stopped run ended on, null when no run stopped on a step.</param>
/// <param name="IsFinished">The last run went past the last step: every row is past.</param>
/// <param name="PastRowCount">Rows from 0 that are past: those above the running line, or up to the stop line.</param>
/// <param name="LoopPass1">The PLC loop counter of depth 1 while a run is active, 0 otherwise.</param>
/// <param name="LoopPass2">The PLC loop counter of depth 2 while a run is active, 0 otherwise.</param>
/// <param name="LoopPass3">The PLC loop counter of depth 3 while a run is active, 0 otherwise.</param>
public sealed record RecipeRunState(
	int? RunningLine,
	int? StopLine,
	bool IsFinished,
	int PastRowCount,
	int LoopPass1,
	int LoopPass2,
	int LoopPass3)
{
	public static RecipeRunState Idle { get; } = new(
		RunningLine: null,
		StopLine: null,
		IsFinished: false,
		PastRowCount: 0,
		LoopPass1: 0,
		LoopPass2: 0,
		LoopPass3: 0);

	public bool IsRunning => RunningLine is not null;

	/// <summary>The execution info the loop pass pills resolve against; inactive outside a run.</summary>
	public PlcExecutionInfo LoopExecution => new(
		RecipeActive: IsRunning,
		ActualLine: RunningLine ?? 0,
		StepCurrentTime: 0f,
		ForLoopCount1: LoopPass1,
		ForLoopCount2: LoopPass2,
		ForLoopCount3: LoopPass3);

	public bool IsPastRow(int rowIndex)
	{
		return IsFinished || rowIndex < PastRowCount;
	}

	public RecipeRunState After(PlcExecutionInfo info, int stepCount)
	{
		if (info.RecipeActive)
		{
			return new RecipeRunState(
				RunningLine: info.ActualLine,
				StopLine: null,
				IsFinished: false,
				PastRowCount: Math.Max(info.ActualLine, 0),
				LoopPass1: info.ForLoopCount1,
				LoopPass2: info.ForLoopCount2,
				LoopPass3: info.ForLoopCount3);
		}

		if (RunningLine is not { } lastActiveLine)
		{
			return this;
		}

		// The PLC reports no end reason: a line at or past the step count is a finished run, a line on a step is a stop
		// there. The inactive emission's own line counts only past the last step, because Empty (link loss, sync off)
		// carries line 0.
		var lastLine = info.ActualLine >= stepCount ? info.ActualLine : lastActiveLine;
		return Ended(lastLine, stepCount);
	}

	/// <summary>A recipe edit or load clears the last run's tints, unless a run is active.</summary>
	public RecipeRunState AfterEdit()
	{
		return IsRunning ? this : Idle;
	}

	private static RecipeRunState Ended(int lastLine, int stepCount)
	{
		if (lastLine >= stepCount)
		{
			return Idle with { IsFinished = true };
		}

		return lastLine < 0
			? Idle
			: Idle with { StopLine = lastLine, PastRowCount = lastLine + 1 };
	}
}
