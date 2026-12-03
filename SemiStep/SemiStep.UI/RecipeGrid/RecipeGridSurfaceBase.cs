using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Reactive.Subjects;

using Avalonia.Threading;

using Microsoft.Extensions.Logging;

using ReactiveUI;

using SemiStep.Core.Recipes;

using SemiStep.UI.Coordinator;
using SemiStep.UI.Localization;
using SemiStep.UI.MessageService;

namespace SemiStep.UI.RecipeGrid;

public abstract class RecipeGridSurfaceBase<TItem> : ReactiveObject, IOrientationGridSurface
	where TItem : class, IDisposable
{
	private readonly ObservableAsPropertyHelper<bool> _isReadOnly;
	private readonly ObservableAsPropertyHelper<int> _selectedStepIndex;
	private readonly ChangeMarkHistory _changeMarkHistory;
	private readonly RecipeCoordinator _coordinator;
	private readonly CompositeDisposable _disposables = [];
	private readonly SerialDisposable _activation = new();
	private readonly RecipeRunStateHolder _runStateHolder;
	private readonly RunStatePainter _runStatePainter;
	private readonly RunningStepFollower _runningStepFollower;
	private readonly RowAnnotationRefresher _rowAnnotationRefresher;
	private readonly HashSet<RecipeRowViewModel> _markedRows = [];
	private readonly ILogger _logger;
	private readonly MessagePanelViewModel _messagePanel;
	private readonly Subject<int?> _selectionRequests = new();
	private readonly Subject<Unit> _editorCloseRequests = new();
	private Recipe _shownRecipe = Recipe.Empty;

	protected RecipeGridSurfaceBase(
		RecipeCoordinator coordinator,
		RecipeRunStateHolder runStateHolder,
		RecipeEditGate editGate,
		RecipeMetadataRegistry recipeMetadataRegistry,
		MessagePanelViewModel messagePanel,
		ChangeMarkHistory changeMarkHistory,
		IScheduler scheduler,
		ILogger logger)
	{
		_coordinator = coordinator;
		_runStateHolder = runStateHolder;
		RecipeMetadataRegistry = recipeMetadataRegistry;
		_messagePanel = messagePanel;
		_changeMarkHistory = changeMarkHistory;
		_logger = logger;

		Items = [];
		Items.CollectionChanged += OnItemsChanged;
		HasChangedMarks = this.WhenAnyValue(x => x.AnyCellChanged);
		_runStatePainter = new RunStatePainter(() => Items.Count, i => RowOf(Items[i]));
		_runningStepFollower = new RunningStepFollower(scheduler).DisposeWith(_disposables);
		_rowAnnotationRefresher = new RowAnnotationRefresher(
			coordinator,
			runStateHolder,
			() => Items.Count,
			i => RowOf(Items[i]));

		CanDeleteStep = this
			.WhenAnyValue(x => x.SelectedStepIndices)
			.Select(indices => indices.Count > 0)
			.DistinctUntilChanged();

		_selectedStepIndex = this
			.WhenAnyValue(x => x.SelectedStepIndices)
			.Select(indices => indices.Count > 0 ? indices[0] : -1)
			.ToProperty(this, x => x.SelectedStepIndex)
			.DisposeWith(_disposables);

		_isReadOnly = editGate.CanEditRecipe
			.Select(canEdit => !canEdit)
			.ToProperty(this, x => x.IsReadOnly)
			.DisposeWith(_disposables);

		EditorMustClose = this
			.WhenAnyValue(x => x.IsReadOnly)
			.Skip(1)
			.Where(readOnly => readOnly)
			.Select(_ => Unit.Default)
			.Merge(_editorCloseRequests);

		_activation.DisposeWith(_disposables);
	}

	public IObservable<Unit> EditorMustClose { get; }

	/// <summary>True from <see cref="Activate"/> to <see cref="Deactivate"/>: the rows are built and current.</summary>
	private bool IsActive => _activation.Disposable is not null;

	protected ObservableCollection<TItem> Items { get; }

	protected RecipeMetadataRegistry RecipeMetadataRegistry { get; }

	public IObservable<bool> CanDeleteStep { get; }

	public IObservable<bool> HasChangedMarks { get; }

	private bool AnyCellChanged
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public bool IsReadOnly => _isReadOnly.Value;

	public int SelectedStepIndex => _selectedStepIndex.Value;

	public IReadOnlyList<int> SelectedStepIndices
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	} = [];

	public int StepCount => Items.Count;

	/// <summary>True while the recipe has no step; set once per applied mutation, so a load never flashes it.</summary>
	public bool IsRecipeEmpty
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public IObservable<int?> SelectionRequests => _selectionRequests.AsObservable();

	/// <summary>Surface to view: the step to scroll into view; scrolling must not move the selection or the focus.</summary>
	public IObservable<int> RunningStepScrollRequests => _runningStepFollower.ScrollRequests;

	protected abstract RecipeRowViewModel RowOf(TItem item);

	// Each handler runs inside the holder's emission, also inside RecipeCoordinator.Mutated, so none may throw out.
	private void SubscribeToRunState(RecipeRunStateHolder runStateHolder, CompositeDisposable activation)
	{
		var context = new LocalizedText(nameof(Resources.ExecutionStateUpdateFailed));
		var highlightGuard = new FaultStreakGuard(_messagePanel, _logger, context);
		var followGuard = new FaultStreakGuard(_messagePanel, _logger, context);
		var loopPassGuard = new FaultStreakGuard(_messagePanel, _logger, context);
		var runStartGuard = new FaultStreakGuard(_messagePanel, _logger, context);

		runStateHolder.States
			.Subscribe(
				state => highlightGuard.Run(() => _runStatePainter.PaintChange(state)),
				exception => ReportAndLog(context, exception))
			.DisposeWith(activation);

		runStateHolder.States
			.Subscribe(
				state => followGuard.Run(() => _runningStepFollower.OnRunStateChanged(state)),
				exception => ReportAndLog(context, exception))
			.DisposeWith(activation);

		runStateHolder.States
			.Select(state => state.LoopExecution)
			.DistinctUntilChanged()
			.Subscribe(
				_ => loopPassGuard.Run(_rowAnnotationRefresher.RefreshLoopPasses),
				exception => ReportAndLog(context, exception))
			.DisposeWith(activation);

		runStateHolder.RunStarts
			.Subscribe(
				_ => runStartGuard.Run(ClearAllChangedMarks),
				exception => ReportAndLog(context, exception))
			.DisposeWith(activation);
	}

	private void ReportAndLog(LocalizedText context, Exception exception)
	{
		ExceptionReporter.ReportAndLog(_messagePanel, _logger, context, exception);
	}

	protected abstract TItem CreateItem(int stepNumber, Step step, ActionDefinition action);

	/// <summary>View to surface: the operator scrolled; auto-scroll pauses for 10 s.</summary>
	public void NotifyOperatorScroll()
	{
		_runningStepFollower.OnOperatorScroll();
	}

	public void UpdateSelection(IReadOnlyList<int> stepIndices)
	{
		SelectedStepIndices = stepIndices;
	}

	public void Dispose()
	{
		DisposeAllItems();
		_disposables.Dispose();
		GC.SuppressFinalize(this);
	}

	/// <summary>A surface built without the router is shown on its own, so initializing it activates it.</summary>
	public void Initialize()
	{
		Activate();
	}

	public void Activate()
	{
		Deactivate();

		_shownRecipe = _coordinator.CurrentRecipe;
		try
		{
			FullRebuild(_shownRecipe);
		}
		catch (UnknownActionKeyException)
		{
			ReleaseRows();
			throw;
		}

		_changeMarkHistory.Restore(_shownRecipe, ShownRows());
		_runStatePainter.PaintAll(_runStateHolder.State);

		// Run the start-time tail from 0 to seed the baseline; a later mutation refreshes only from its own index.
		_rowAnnotationRefresher.Refresh(startTimesFromIndex: 0);
		IsRecipeEmpty = Items.Count == 0;

		// Subscribed after the paint: the holder's current-state replay then finds the rows already painted.
		var activation = new CompositeDisposable();
		SubscribeToRunState(_runStateHolder, activation);
		_coordinator.Mutated += OnMutation;
		Disposable.Create(() => _coordinator.Mutated -= OnMutation)
			.DisposeWith(activation);
		_activation.Disposable = activation;
	}

	// IsRecipeEmpty keeps its value: the router still reads this surface until it publishes the new orientation.
	public void Deactivate()
	{
		if (!IsActive)
		{
			return;
		}

		_changeMarkHistory.Capture(_shownRecipe, ShownRows());
		_activation.Disposable = null;
		ReleaseRows();
	}

	private void ReleaseRows()
	{
		DisposeAllItems();
		Items.Clear();
		_shownRecipe = Recipe.Empty;
	}

	public void RequestEditorClose()
	{
		_editorCloseRequests.OnNext(Unit.Default);
	}

	public void OnMutation(MutationSignal signal)
	{
		Dispatcher.UIThread.VerifyAccess();

		var selectionSnapshot = SelectedStepIndices;
		var recipe = _coordinator.CurrentRecipe;

		_logger.LogInformation(
			"Mutation signal received: {Kind} StepCount={StepCount}",
			signal.GetType().Name,
			recipe.StepCount);

		// Two signals queued off the UI thread both find the final recipe; the second must not capture or restore the
		// rows the first one already moved to that recipe.
		var isShownRecipe = ReferenceEquals(recipe, _shownRecipe);

		// The rows still show the outgoing state here; Core already holds the incoming recipe.
		if (!isShownRecipe)
		{
			_changeMarkHistory.Capture(_shownRecipe, ShownRows());
		}

		_shownRecipe = recipe;

		// The surface subscribes at each activation, so it is the last Mutated handler; the catch reports the failure to
		// the message panel instead of letting RaiseMutatedSafely log it unseen.
		try
		{
			switch (signal)
			{
				case MutationSignal.PropertyUpdated(var stepIndex):
					UpdateSingleItemInPlace(recipe, stepIndex);
					break;

				case MutationSignal.StepAppended(var index):
					AppendItem(recipe, index);
					break;

				case MutationSignal.StepsInserted(var startIndex, var count):
					InsertItems(recipe, startIndex, count);
					break;

				case MutationSignal.StepRemoved(var removedIndex):
					RemoveItem(removedIndex);
					break;

				case MutationSignal.StepsRemoved(var removedIndices):
					RemoveItems(removedIndices);
					break;

				case MutationSignal.StepActionChanged(var stepIndex):
					RebuildItem(recipe, stepIndex);
					break;

				case MutationSignal.RecipeReplaced:
					FullRebuild(recipe);
					if (!isShownRecipe)
					{
						_changeMarkHistory.Restore(recipe, ShownRows());
					}

					break;

				case MutationSignal.StateRefreshed:
					return;
			}

			_runStatePainter.PaintAll(_runStateHolder.State);
		}
		catch (UnknownActionKeyException exception)
		{
			var context = new LocalizedText(nameof(Resources.RecipeTableUpdateFailed));
			_logger.LogError(exception, "{Context} for {Kind}", context.Invariant, signal.GetType().Name);
			ExceptionReporter.Report(_messagePanel, context, exception);
			_runStatePainter.PaintAll(_runStateHolder.State);
			return;
		}

		switch (signal)
		{
			case MutationSignal.StepsInserted:
			case MutationSignal.StepRemoved:
			case MutationSignal.StepsRemoved:
			case MutationSignal.RecipeReplaced:
			{
				var shifted = ShiftSelection(selectionSnapshot, signal);
				if (!SelectedStepIndices.SequenceEqual(shifted))
				{
					SelectedStepIndices = shifted;
				}

				break;
			}
		}

		_rowAnnotationRefresher.Refresh(RefreshStartIndexFor(signal));
		IsRecipeEmpty = Items.Count == 0;
	}

	private RecipeRowViewModel[] ShownRows()
	{
		return [.. Items.Select(RowOf)];
	}

	// Pure projection of the selection through the same index transaction the switch applied to Items.
	private static IReadOnlyList<int> ShiftSelection(IReadOnlyList<int> selection, MutationSignal signal)
	{
		switch (signal)
		{
			case MutationSignal.StepsInserted(var startIndex, var count):
				return [.. selection.Select(index => index >= startIndex ? index + count : index)];

			case MutationSignal.StepRemoved(var removedIndex):
				return [.. selection
					.Where(index => index != removedIndex)
					.Select(index => index > removedIndex ? index - 1 : index)];

			case MutationSignal.StepsRemoved(var removedIndices):
				var removedSet = removedIndices.ToHashSet();
				return [.. selection
					.Where(index => !removedSet.Contains(index))
					.Select(index => index - removedIndices.Count(removed => removed < index))];

			case MutationSignal.RecipeReplaced:
				return [];

			default:
				return selection;
		}
	}

	// start-time[i] depends only on steps 0..i-1, so refreshing from the mutation index is safe; loop-depth can change earlier rows, so it stays a full scan.
	private static int RefreshStartIndexFor(MutationSignal signal)
	{
		var fromIndex = signal switch
		{
			MutationSignal.PropertyUpdated(var stepIndex) => stepIndex,
			MutationSignal.StepAppended(var index) => index,
			MutationSignal.StepsInserted(var startIndex, _) => startIndex,
			MutationSignal.StepRemoved(var removedIndex) => removedIndex,
			MutationSignal.StepsRemoved(var removedIndices) => removedIndices.Length > 0 ? removedIndices.Min() : 0,
			MutationSignal.StepActionChanged(var stepIndex) => stepIndex,
			_ => 0
		};

		return Math.Max(fromIndex, 0);
	}

	// The cache is written here, not only through the view's echo: after a remove the DataGrid already shows the
	// requested row and raises no SelectionChanged for it.
	public void RequestSelection(int? stepIndex)
	{
		if (_disposables.IsDisposed)
		{
			return;
		}

		if (stepIndex is null)
		{
			SelectedStepIndices = [];
		}
		else if (stepIndex >= 0 && stepIndex < Items.Count)
		{
			SelectedStepIndices = [stepIndex.Value];
		}

		_selectionRequests.OnNext(stepIndex);
	}

	public void ClearAllChangedMarks()
	{
		foreach (var item in Items)
		{
			RowOf(item).ClearAllChanged();
		}
	}

	public void ClearChangedByClickAway(RecipeRowViewModel row, string columnKey)
	{
		for (var i = 0; i < Items.Count; i++)
		{
			if (ReferenceEquals(RowOf(Items[i]), row))
			{
				ClearCellMark(i, columnKey);
				return;
			}
		}
	}

	// By index: the mutation the edit raised may have replaced the edited item.
	private void ClearCellMark(int stepIndex, string columnKey)
	{
		if (stepIndex >= 0 && stepIndex < Items.Count)
		{
			RowOf(Items[stepIndex]).ClearChanged(columnKey);
		}
	}

	private void OnCellValueChanged(TItem item, string columnKey, string? value)
	{
		if (value is null)
		{
			return;
		}

		if (IsReadOnly)
		{
			return;
		}

		var stepIndex = Items.IndexOf(item);
		if (stepIndex < 0)
		{
			return;
		}

		var result = _coordinator.UpdateStepProperty(stepIndex, columnKey, value);

		if (result.IsFailed)
		{
			_messagePanel.ReportFailure(
				result,
				string.Format(CultureInfo.InvariantCulture, Resources.StepFormat, stepIndex + 1));
			return;
		}

		ClearCellMark(stepIndex, columnKey);
	}

	private void OnSelectorValueChanged(TItem item, SelectorEdit selectorEdit)
	{
		if (IsReadOnly)
		{
			return;
		}

		var stepIndex = Items.IndexOf(item);
		if (stepIndex < 0)
		{
			return;
		}

		var result = _coordinator.UpdateStepForSelectorChange(
			stepIndex,
			selectorEdit.SelectorKey,
			selectorEdit.Value,
			selectorEdit.ColumnsToDrop,
			selectorEdit.ColumnsToSeed);

		if (result.IsFailed)
		{
			_messagePanel.ReportFailure(
				result,
				string.Format(CultureInfo.InvariantCulture, Resources.StepFormat, stepIndex + 1));
			return;
		}

		RowOf(item).RecomputeInapplicableColumns();
		ClearCellMark(stepIndex, selectorEdit.SelectorKey);
	}

	private void OnActionChanged(TItem item, int newActionId)
	{
		if (IsReadOnly)
		{
			return;
		}

		var stepIndex = Items.IndexOf(item);
		if (stepIndex < 0)
		{
			return;
		}

		var result = _coordinator.ChangeStepAction(stepIndex, newActionId);

		if (result.IsFailed)
		{
			_messagePanel.ReportFailure(
				result,
				string.Format(CultureInfo.InvariantCulture, Resources.StepActionChangeFailedFormat, stepIndex + 1));
			return;
		}

		RequestSelection(result.Value);
	}

	private void UpdateSingleItemInPlace(Recipe recipe, int stepIndex)
	{
		if (stepIndex < 0 || stepIndex >= recipe.StepCount)
		{
			_logger.LogWarning(
				"Stale PropertyUpdated signal dropped: stepIndex={StepIndex} out of recipe range (StepCount={StepCount})",
				stepIndex,
				recipe.StepCount);
			return;
		}

		if (stepIndex >= Items.Count)
		{
			_logger.LogWarning(
				"Stale PropertyUpdated signal dropped: stepIndex={StepIndex} exceeds Items.Count={ItemCount}",
				stepIndex,
				Items.Count);
			return;
		}

		RecipeRowUpdateSynchronizer.ApplyPropertyUpdate(RowOf(Items[stepIndex]), recipe.Steps[stepIndex]);
	}

	private void AppendItem(Recipe recipe, int index)
	{
		if (index < 0 || index >= recipe.StepCount)
		{
			_logger.LogWarning(
				"Stale StepAppended signal dropped: index={Index} out of recipe range (StepCount={StepCount})",
				index,
				recipe.StepCount);
			return;
		}

		Items.Add(CreateItemChecked(recipe.Steps[index], index + 1));
	}

	private void InsertItems(Recipe recipe, int startIndex, int count)
	{
		if (startIndex < 0 || count <= 0 || startIndex + count > recipe.StepCount)
		{
			_logger.LogWarning(
				"Stale StepsInserted signal dropped: startIndex={StartIndex}, count={Count}, recipe StepCount={StepCount}",
				startIndex,
				count,
				recipe.StepCount);
			return;
		}

		if (startIndex > Items.Count)
		{
			_logger.LogWarning(
				"Stale StepsInserted signal dropped: startIndex={StartIndex} exceeds Items.Count={ItemCount}",
				startIndex,
				Items.Count);
			return;
		}

		for (var i = 0; i < count; i++)
		{
			var index = startIndex + i;
			Items.Insert(index, CreateItemChecked(recipe.Steps[index], index + 1));
		}

		RenumberItems(startIndex + count);
	}

	private void RemoveItem(int removedIndex)
	{
		if (removedIndex < 0 || removedIndex >= Items.Count)
		{
			_logger.LogWarning(
				"Stale StepRemoved signal dropped: removedIndex={RemovedIndex} out of Items range (Count={ItemCount})",
				removedIndex,
				Items.Count);
			return;
		}

		DisposeItem(Items[removedIndex]);
		Items.RemoveAt(removedIndex);
		RenumberItems(removedIndex);
	}

	private void RemoveItems(IReadOnlyList<int> removedIndices)
	{
		if (removedIndices.Count == 0)
		{
			return;
		}

		foreach (var index in removedIndices)
		{
			if (index < 0 || index >= Items.Count)
			{
				_logger.LogWarning(
					"Stale StepsRemoved signal dropped: index={Index} out of Items range (Count={ItemCount})",
					index,
					Items.Count);
				return;
			}
		}

		foreach (var index in removedIndices.OrderByDescending(i => i))
		{
			DisposeItem(Items[index]);
			Items.RemoveAt(index);
		}

		var minIndex = removedIndices.Min();
		RenumberItems(minIndex);
	}

	private void RebuildItem(Recipe recipe, int stepIndex)
	{
		if (stepIndex < 0 || stepIndex >= recipe.StepCount || stepIndex >= Items.Count)
		{
			_logger.LogWarning(
				"Stale StepActionChanged signal dropped: stepIndex={StepIndex}, recipe StepCount={StepCount}, Items.Count={ItemCount}",
				stepIndex,
				recipe.StepCount,
				Items.Count);
			return;
		}

		var previousStep = RowOf(Items[stepIndex]).CurrentStep;
		var step = recipe.Steps[stepIndex];
		var item = CreateItemChecked(step, stepIndex + 1);
		DisposeItem(Items[stepIndex]);
		Items[stepIndex] = item;

		RowOf(item).MarkChanged(RecipeRowViewModel.ChangedValueKeys(previousStep, step));
	}

	private void RenumberItems(int fromIndex)
	{
		for (var i = fromIndex; i < Items.Count; i++)
		{
			RowOf(Items[i]).UpdateStepNumber(i + 1);
		}
	}

	private void FullRebuild(Recipe recipe)
	{
		DisposeAllItems();
		Items.Clear();

		for (var i = 0; i < recipe.StepCount; i++)
		{
			Items.Add(CreateItemChecked(recipe.Steps[i], i + 1));
		}
	}

	public IReadOnlyList<Step> CollectSelectedSteps()
	{
		var recipe = _coordinator.CurrentRecipe;

		return [.. SelectedStepIndices
			.OrderBy(i => i)
			.Select(i => recipe.Steps[i])];
	}

	// Throws rather than skips: a skipped step desyncs Items.Count from StepCount and breaks index-based dispatch.
	private TItem CreateItemChecked(Step step, int stepNumber)
	{
		if (!RecipeMetadataRegistry.TryGetAction(step.ActionKey, out var action))
		{
			throw new UnknownActionKeyException(
				$"Step {stepNumber}: unknown action key '{step.ActionKey}'");
		}

		var item = CreateItem(stepNumber, step, action);

		var row = RowOf(item);
		row.PropertyValueChanged += (columnKey, value) => OnCellValueChanged(item, columnKey, value);
		row.ActionChanged += actionId => OnActionChanged(item, actionId);
		row.SelectorValueChanged += selectorEdit => OnSelectorValueChanged(item, selectorEdit);
		row.PropertyChanged += OnRowPropertyChanged;

		return item;
	}

	private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName == nameof(RecipeRowViewModel.ChangedColumns) && sender is RecipeRowViewModel row)
		{
			TrackMarks(row);
			AnyCellChanged = _markedRows.Count > 0;
		}
	}

	private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
	{
		if (e.Action == NotifyCollectionChangedAction.Reset)
		{
			_markedRows.Clear();
			foreach (var item in Items)
			{
				TrackMarks(RowOf(item));
			}
		}
		else
		{
			foreach (var item in e.OldItems?.OfType<TItem>() ?? [])
			{
				_markedRows.Remove(RowOf(item));
			}

			foreach (var item in e.NewItems?.OfType<TItem>() ?? [])
			{
				TrackMarks(RowOf(item));
			}
		}

		AnyCellChanged = _markedRows.Count > 0;
	}

	private void TrackMarks(RecipeRowViewModel row)
	{
		if (row.ChangedColumns.Count > 0)
		{
			_markedRows.Add(row);
		}
		else
		{
			_markedRows.Remove(row);
		}
	}

	private void DisposeItem(TItem item)
	{
		RowOf(item).PropertyChanged -= OnRowPropertyChanged;
		item.Dispose();
	}

	private void DisposeAllItems()
	{
		foreach (var item in Items)
		{
			DisposeItem(item);
		}
	}
}
