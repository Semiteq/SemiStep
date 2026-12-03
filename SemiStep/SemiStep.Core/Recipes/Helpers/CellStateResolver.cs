namespace SemiStep.Core.Recipes.Helpers;

public static class CellStateResolver
{
	/// <summary>
	/// True when the column is not in the step's active set. Always false for the action column and for
	/// read-only columns, so a cell is never both read-only and inapplicable.
	/// </summary>
	public static bool IsInapplicable(GridColumnDefinition column, IReadOnlySet<string> activeColumnKeys)
	{
		ArgumentNullException.ThrowIfNull(activeColumnKeys);

		return column.Key != StepValueParser.ActionColumnKey
			&& !column.ReadOnly
			&& !activeColumnKeys.Contains(column.Key);
	}
}
