namespace SemiStep.UI.RecipeGrid;

/// <summary>
/// A selector edit with the columns it deactivates and activates; Core resolves the seed defaults and applies
/// the edit as one undo unit.
/// </summary>
public sealed record SelectorEdit(
	string SelectorKey,
	string Value,
	IReadOnlyCollection<string> ColumnsToDrop,
	IReadOnlyCollection<string> ColumnsToSeed);
