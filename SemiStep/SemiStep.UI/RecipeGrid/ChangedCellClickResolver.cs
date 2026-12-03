namespace SemiStep.UI.RecipeGrid;

/// <summary>The changed-cell click-away rule without Avalonia types; see cell-change-highlight.md.</summary>
internal static class ChangedCellClickResolver
{
	internal static (
		(RecipeRowViewModel Row, string ColumnKey)? CellToClear,
		(RecipeRowViewModel Row, string ColumnKey)? NewPending) Resolve(
		(RecipeRowViewModel Row, string ColumnKey)? pending,
		RecipeRowViewModel? pressedRow,
		string? pressedColumnKey)
	{
		var newPending = pressedRow is not null
			&& pressedColumnKey is not null
			&& pressedRow.IsChanged(pressedColumnKey)
				? (pressedRow, pressedColumnKey)
				: ((RecipeRowViewModel Row, string ColumnKey)?)null;

		if (pending is not { } current)
		{
			return (null, newPending);
		}

		var pressedSameAsPending = pressedRow is not null
			&& pressedColumnKey is not null
			&& ReferenceEquals(current.Row, pressedRow)
			&& string.Equals(current.ColumnKey, pressedColumnKey, StringComparison.OrdinalIgnoreCase);

		return (pressedSameAsPending ? null : current, newPending);
	}
}
