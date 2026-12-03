namespace SemiStep.UI.RecipeGrid;

/// <summary>What <see cref="ActiveRecipeGridSurface"/> needs from an orientation's surface to flip.</summary>
internal interface IOrientationGridSurface : IRecipeGridSurface
{
	/// <summary>
	/// Builds rows from the session, restores their marks from the shared history, paints the run state, and starts
	/// following edits and the run.
	/// </summary>
	void Activate();

	/// <summary>Captures the marks into the shared history, stops following edits and the run, frees the rows.</summary>
	void Deactivate();

	/// <summary>Raises <see cref="IRecipeGridSurface.EditorMustClose"/>; the view commits its open editor.</summary>
	void RequestEditorClose();
}
