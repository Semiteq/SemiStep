namespace SemiStep.UI.RecipeGrid;

/// <summary>
/// Writes the running, past and stop flags of a surface's rows from <see cref="RecipeRunState"/>. It derives nothing;
/// see docs/architecture/recipe-grid-surface.md.
/// </summary>
internal sealed class RunStatePainter(Func<int> rowCount, Func<int, RecipeRowViewModel> rowAt)
{
	private readonly Func<int> _rowCount = rowCount;
	private readonly Func<int, RecipeRowViewModel> _rowAt = rowAt;

	private RecipeRunState _painted = RecipeRunState.Idle;

	/// <summary>Paints every row; call after rows were added, removed, replaced or built.</summary>
	public void PaintAll(RecipeRunState state)
	{
		// Rows start unflagged and the last paint left every row unflagged, so there is nothing to write.
		if (state == RecipeRunState.Idle && _painted == RecipeRunState.Idle)
		{
			return;
		}

		PaintRows(state, 0, _rowCount() - 1);
		_painted = state;
	}

	/// <summary>Paints only the rows whose flags differ between the last painted state and this one.</summary>
	public void PaintChange(RecipeRunState state)
	{
		if (state == _painted)
		{
			return;
		}

		if (state.IsFinished != _painted.IsFinished)
		{
			PaintRows(state, 0, _rowCount() - 1);
		}
		else
		{
			var (firstRow, lastRow) = ChangedSpan(_painted, state);
			PaintRows(state, firstRow, lastRow);
		}

		_painted = state;
	}

	// A row keeps its flags unless it lies between the two past range ends or on a running or stop line.
	private static (int FirstRow, int LastRow) ChangedSpan(RecipeRunState before, RecipeRunState after)
	{
		var firstRow = int.MaxValue;
		var lastRow = int.MinValue;
		if (before.PastRowCount != after.PastRowCount)
		{
			firstRow = Math.Min(before.PastRowCount, after.PastRowCount);
			lastRow = Math.Max(before.PastRowCount, after.PastRowCount) - 1;
		}

		foreach (var line in (ReadOnlySpan<int?>)[before.RunningLine, after.RunningLine, before.StopLine, after.StopLine])
		{
			if (line is { } row)
			{
				firstRow = Math.Min(firstRow, row);
				lastRow = Math.Max(lastRow, row);
			}
		}

		return (firstRow, lastRow);
	}

	private void PaintRows(RecipeRunState state, int firstRow, int lastRow)
	{
		var end = Math.Min(lastRow, _rowCount() - 1);
		for (var i = Math.Max(firstRow, 0); i <= end; i++)
		{
			var row = _rowAt(i);
			row.IsCurrentStep = i == state.RunningLine;
			row.IsPastStep = state.IsPastRow(i);
			row.IsStopStep = i == state.StopLine;
		}
	}
}
