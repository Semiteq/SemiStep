using System.Reactive.Linq;

using Avalonia.Threading;

using FluentResults;

using Microsoft.Extensions.Logging;

using SemiStep.Core.Recipes;
using SemiStep.Core.Recipes.Import;

using SemiStep.UI.MessageService;

namespace SemiStep.UI.Coordinator;

/// <summary>
/// The recipe-change hub: every change of the session recipe, from an edit, a file or the PLC, ends in one
/// <see cref="Mutated"/> and one message panel rebuild.
/// </summary>
public sealed class RecipeCoordinator
{
	private readonly CsvService _csvService;
	private readonly ILogger<RecipeCoordinator> _logger;
	private readonly MessagePanelViewModel _messagePanel;
	private readonly RecipeMetadataRegistry _recipeMetadataRegistry;
	private readonly RecipeSession _session;

	public RecipeCoordinator(
		RecipeSession session,
		CsvService csvService,
		RecipeMetadataRegistry recipeMetadataRegistry,
		MessagePanelViewModel messagePanel,
		ILogger<RecipeCoordinator> logger)
	{
		_session = session;
		_csvService = csvService;
		_recipeMetadataRegistry = recipeMetadataRegistry;
		_messagePanel = messagePanel;
		_logger = logger;

		IsDirtyChanges = AfterEachMutation(() => _session.IsDirty);
		CanUndoChanges = AfterEachMutation(() => _session.CanUndo);
		CanRedoChanges = AfterEachMutation(() => _session.CanRedo);
	}

	public event Action<MutationSignal>? Mutated;

	/// <summary>The session recipe was replaced by the PLC recipe, by a conflict take or a reconnect take.</summary>
	public event Action? PlcRecipeTaken;

	public Recipe CurrentRecipe => _session.Current;

	public RecipeSnapshot Snapshot => _session.Snapshot.IsSuccess
		? _session.Snapshot.Value
		: RecipeSnapshot.Empty;

	public bool IsDirty => _session.IsDirty;

	// IsDirtyChanges, CanUndoChanges and CanRedoChanges emit the current value on subscription, then the value after
	// each Mutated without repeats, on the UI thread.
	public IObservable<bool> IsDirtyChanges { get; }
	public IObservable<bool> CanUndoChanges { get; }
	public IObservable<bool> CanRedoChanges { get; }

	public int GetDefaultActionId()
	{
		return _recipeMetadataRegistry.GetAllActions() is [var firstAction, ..]
			? firstAction.Id
			: throw new InvalidOperationException("No actions are defined in the configuration.");
	}

	public Result<int?> AppendStep(int actionId)
	{
		var result = _session.AppendStep(actionId);
		return Track(result, new MutationSignal.StepAppended(_session.Current.StepCount - 1));
	}

	public Result<int?> InsertStep(int index, int actionId)
	{
		return Track(
			_session.InsertStep(index, actionId),
			new MutationSignal.StepsInserted(index, 1));
	}

	public Result<int?> RemoveStep(int index)
	{
		return Track(
			_session.RemoveStep(index),
			new MutationSignal.StepRemoved(index));
	}

	public Result<int?> RemoveSteps(IReadOnlyList<int> indices)
	{
		return Track(
			_session.RemoveSteps(indices),
			new MutationSignal.StepsRemoved([.. indices]));
	}

	public Result<int?> InsertSteps(int startIndex, IReadOnlyList<Step> steps)
	{
		return Track(
			_session.InsertSteps(startIndex, steps),
			new MutationSignal.StepsInserted(startIndex, steps.Count));
	}

	public Result<int?> ChangeStepAction(int stepIndex, int newActionId)
	{
		return Track(
			_session.ChangeStepAction(stepIndex, newActionId),
			new MutationSignal.StepActionChanged(stepIndex));
	}

	public Result UpdateStepProperty(int stepIndex, string columnKey, string value)
	{
		return TrackVoid(
			_session.UpdateStepProperty(stepIndex, columnKey, value),
			new MutationSignal.PropertyUpdated(stepIndex));
	}

	public Result UpdateStepForSelectorChange(
		int stepIndex,
		string selectorKey,
		string value,
		IReadOnlyCollection<string> columnsToDrop,
		IReadOnlyCollection<string> columnsToSeed)
	{
		return TrackVoid(
			_session.UpdateStepForSelectorChange(stepIndex, selectorKey, value, columnsToDrop, columnsToSeed),
			new MutationSignal.PropertyUpdated(stepIndex));
	}

	public Result Undo()
	{
		return TrackVoid(_session.Undo(), new MutationSignal.RecipeReplaced());
	}

	public Result Redo()
	{
		return TrackVoid(_session.Redo(), new MutationSignal.RecipeReplaced());
	}

	public Result NewRecipe()
	{
		return TrackVoid(_session.Reset(), new MutationSignal.RecipeReplaced());
	}

	/// <summary>Call on the UI thread: the awaits resume on it, so the session changes there.</summary>
	public async Task<Result> LoadRecipeAsync(string filePath)
	{
		_logger.LogInformation("Loading recipe from file: {FilePath}", filePath);

		var loadResult = await _csvService.LoadAsync(filePath);
		var result = loadResult.IsFailed
			? loadResult.ToResult()
			: ApplyLoadedRecipe(loadResult);

		if (result.IsFailed)
		{
			RebuildMessagePanel();
			_logger.LogWarning(
				"Failed to load recipe from {FilePath}: {Errors}",
				filePath,
				result.FormatErrors());
			return result;
		}

		_logger.LogInformation(
			"Loaded recipe from {FilePath}: {StepCount} steps",
			filePath,
			_session.Current.StepCount);

		DispatchMutation(new MutationSignal.RecipeReplaced());
		RebuildMessagePanel();

		return result;
	}

	private Result ApplyLoadedRecipe(Result<Recipe> loadResult)
	{
		var validateResult = _session.LoadAsCurrentValidated(loadResult.Value);
		if (validateResult.IsFailed)
		{
			return validateResult;
		}

		_session.MarkSaved();

		// Carry only the CSV load-integrity warning. RebuildMessagePanel -> RefreshReasons already shows the structural
		// reasons; merging them here double-counts and hides the load warning behind the Warning type the VM inspects.
		return Result.Ok().WithReasons(loadResult.Successes);
	}

	/// <summary>Call on the UI thread: the awaits resume on it, so the session changes there.</summary>
	public async Task<Result> SaveRecipeAsync(string filePath)
	{
		var recipe = _session.Current;
		_logger.LogInformation(
			"Saving recipe to file: {FilePath}, StepCount={StepCount}",
			filePath,
			recipe.StepCount);

		var result = await _csvService.SaveAsync(recipe, filePath);

		if (result.IsFailed)
		{
			_logger.LogError("Failed to save recipe to {FilePath}: {Errors}",
				filePath,
				result.FormatErrors());
		}
		else
		{
			_session.MarkSaved(recipe);
			_logger.LogInformation("Saved recipe to {FilePath}", filePath);
			// Not a step-graph mutation; subscribers refresh window-title / IsDirty / status.
			DispatchMutation(new MutationSignal.StateRefreshed());
		}

		RebuildMessagePanel();

		return result;
	}

	/// <summary>
	/// Ends a PLC take: a replaced session recipe raises <see cref="MutationSignal.RecipeReplaced"/> and
	/// <see cref="PlcRecipeTaken"/>; the message panel rebuilds either way.
	/// </summary>
	public void CompletePlcTake(bool isRecipeReplaced)
	{
		if (isRecipeReplaced)
		{
			DispatchMutation(new MutationSignal.RecipeReplaced());
			PlcRecipeTaken?.Invoke();
		}

		RebuildMessagePanel();
	}

	private IObservable<bool> AfterEachMutation(Func<bool> read)
	{
		return Observable
			.Defer(() => Observable
				.FromEvent<MutationSignal>(handler => Mutated += handler, handler => Mutated -= handler)
				.Select(_ => read())
				.StartWith(read()))
			.DistinctUntilChanged();
	}

	private Result<int?> Track(Result<MutationOutcome> result, MutationSignal signal)
	{
		RebuildMessagePanel();

		if (result.IsFailed)
		{
			return result.ToResult<int?>();
		}

		var outcome = result.Value;
		DispatchMutation(signal);
		return Result.Ok(outcome.SuggestedSelectionIndex).WithReasons(result.Reasons);
	}

	private Result TrackVoid(Result result, MutationSignal signal)
	{
		RebuildMessagePanel();

		if (result.IsFailed)
		{
			return result;
		}

		DispatchMutation(signal);
		return result;
	}

	private void DispatchMutation(MutationSignal signal)
	{
		_logger.LogInformation(
			"Mutation dispatched: {Kind} StepCount={StepCount}",
			signal.GetType().Name,
			_session.Current.StepCount);

		// PLC paths may resume off-thread; the grid sink asserts UI-thread, so marshal explicitly.
		if (Dispatcher.UIThread.CheckAccess())
		{
			RaiseMutatedSafely(signal);
		}
		else
		{
			Dispatcher.UIThread.Post(() => RaiseMutatedSafely(signal));
		}
	}

	private void RaiseMutatedSafely(MutationSignal signal)
	{
		try
		{
			_messagePanel.ClearOperation();
			Mutated?.Invoke(signal);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Mutated event handler threw");
		}
	}

	private void RebuildMessagePanel()
	{
		// Panel shows the current recipe's validity, not operation outcomes; failed-analysis errors
		// are surfaced transiently by the initiating VM and must not leak here.
		IEnumerable<IReason> reasons = _session.Snapshot.IsSuccess
			? _session.Snapshot.Reasons
			: Array.Empty<IReason>();
		_messagePanel.RefreshReasons(reasons);
	}
}
