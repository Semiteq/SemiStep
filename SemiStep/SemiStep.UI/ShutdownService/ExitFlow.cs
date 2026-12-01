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

	/// <summary>
	/// While a dialog, a picker or the busy look is in front, the request is ignored. In a flow phase with nothing in
	/// front, the request is kept and runs the exit checks when the flow ends. Otherwise the window asks before it
	/// closes when the recipe has unsaved changes or the PLC check is due.
	/// </summary>
	public CloseRequestAction HandleCloseRequest(bool isDirty, bool isBusy)
	{
		if (_appFlows.IsDialogShown || isBusy)
		{
			return CloseRequestAction.BringFrontWindowForward;
		}

		if (!_appFlows.IsIdle)
		{
			_appFlows.KeepCloseRequest();

			return CloseRequestAction.Kept;
		}

		if (isDirty)
		{
			return CloseRequestAction.AskUnsavedChanges;
		}

		return _plcExit.IsDue ? CloseRequestAction.CheckPlc : CloseRequestAction.Close;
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
