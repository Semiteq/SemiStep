using SemiStep.UI.Coordinator;
using SemiStep.UI.RecipeFile;

namespace SemiStep.UI.ShutdownService;

/// <summary>
/// The exit sequence inside one app flow: the unsaved-changes prompt, its answer, then the PLC check. A conflict that
/// starts during it waits for the flow and compares again if the window stays. UI thread only.
/// </summary>
public sealed class ExitFlow(AppFlows appFlows, RecipeFileViewModel recipeFile, PlcExitCheck plcExit)
{
	private readonly AppFlows _appFlows = appFlows;
	private readonly RecipeFileViewModel _recipeFile = recipeFile;
	private readonly PlcExitCheck _plcExit = plcExit;

	/// <summary>The window must ask before it closes: the recipe has unsaved changes, or the PLC check is due.</summary>
	public bool IsDue(bool isDirty)
	{
		return isDirty || _plcExit.IsDue;
	}

	/// <summary>
	/// Calls <paramref name="closeWindow"/> inside the flow, so a conflict that waited for it ends with the window
	/// instead of comparing again.
	/// </summary>
	/// <param name="askUnsavedChanges">Shows the unsaved-changes prompt; null for a recipe without unsaved changes.</param>
	/// <param name="closeWindow">Closes the window without running the exit checks again.</param>
	public async Task CloseOrKeepAsync(Func<Task<UnsavedChangesChoice>>? askUnsavedChanges, Action closeWindow)
	{
		using var flow = _appFlows.Begin();
		if (askUnsavedChanges is null)
		{
			CloseWhen(await _plcExit.MayCloseAsync(), closeWindow);
			return;
		}

		UnsavedChangesChoice choice;
		using (_appFlows.ShowDialog())
		{
			choice = await askUnsavedChanges();
		}

		await CloseOrKeepAfterAsync(choice, closeWindow);
	}

	/// <summary>Keeps the window when the answer keeps the recipe, a save fails, or the PLC check keeps it.</summary>
	public async Task CloseOrKeepAfterAsync(UnsavedChangesChoice choice, Action closeWindow)
	{
		using var flow = _appFlows.Begin();
		var mayClose = await _recipeFile.ResolveUnsavedChangesAsync(choice) && await _plcExit.MayCloseAsync();
		CloseWhen(mayClose, closeWindow);
	}

	private static void CloseWhen(bool mayClose, Action closeWindow)
	{
		if (mayClose)
		{
			closeWindow();
		}
	}
}
