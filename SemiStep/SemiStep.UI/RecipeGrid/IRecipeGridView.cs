namespace SemiStep.UI.RecipeGrid;

/// <summary>What <see cref="RecipeGridHost"/> needs from a grid view, whatever its orientation.</summary>
internal interface IRecipeGridView
{
	object? DataContext { get; set; }

	bool IsEditing { get; }

	void FocusGrid();

	/// <summary>Re-applies the surface's selection to the native control, which went stale while the view was away.</summary>
	void SyncSelectionFromSurface();
}
