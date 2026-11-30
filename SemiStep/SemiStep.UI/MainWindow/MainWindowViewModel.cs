using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Reactive.Subjects;

using Microsoft.Extensions.Logging;

using ReactiveUI;

using SemiStep.Core.Configuration;
using SemiStep.Core.Plc;

using SemiStep.UI.Clipboard;
using SemiStep.UI.Coordinator;
using SemiStep.UI.Localization;
using SemiStep.UI.MessageService;
using SemiStep.UI.Plc;
using SemiStep.UI.RecipeFile;
using SemiStep.UI.RecipeGrid;
using SemiStep.UI.StyleEditor;

namespace SemiStep.UI.MainWindow;

public class MainWindowViewModel : ReactiveObject, IDisposable
{
	private readonly RecipeCoordinator _coordinator;
	private readonly CompositeDisposable _disposables = [];
	private readonly Subject<SyncToggleDirection> _syncToggle = new();
	private readonly ILogger<MainWindowViewModel> _logger;
	private readonly Func<GridStyleEditorViewModel> _gridStyleEditorViewModelFactory;
	private readonly ObservableAsPropertyHelper<bool> _isTransposedOrientation;
	private readonly ObservableAsPropertyHelper<string> _windowTitle;
	private readonly ObservableAsPropertyHelper<bool> _isBusy;
	private bool _isSyncShownEnabled;

	public MainWindowViewModel(
		RecipeCoordinator coordinator,
		ActiveRecipeGridSurface recipeGrid,
		RecipeCommandsViewModel recipeCommands,
		ClipboardViewModel clipboard,
		RecipeFileViewModel recipeFile,
		MessagePanelViewModel messagePanel,
		PlcMonitorViewModel plcMonitor,
		PlcLinkAddress linkAddress,
		Func<GridStyleEditorViewModel> gridStyleEditorViewModelFactory,
		IScheduler scheduler,
		ILogger<MainWindowViewModel> logger)
	{
		_coordinator = coordinator;
		_logger = logger;
		_gridStyleEditorViewModelFactory = gridStyleEditorViewModelFactory;
		RecipeGrid = recipeGrid;
		RecipeCommands = recipeCommands;
		Clipboard = clipboard;
		RecipeFile = recipeFile;
		MessagePanel = messagePanel;
		PlcMonitor = plcMonitor;

		ShowStyleEditorInteraction = new Interaction<GridStyleEditorViewModel, Unit>();
		ResolveConflictInteraction = new Interaction<PlcConflictDialogViewModel, bool?>();
		RequestCloseInteraction = new Interaction<Unit, Unit>();

		ExitCommand = ReactiveCommand.CreateFromTask(RequestCloseAsync);
		ToggleSyncCommand = ReactiveCommand.CreateFromTask(ExecuteToggleSyncAsync);
		OpenStyleEditorCommand = ReactiveCommand.CreateFromTask(ExecuteOpenStyleEditorAsync);
		ToggleToolBarCommand = ReactiveCommand.Create(ExecuteToggleToolBar);
		ToggleOrientationCommand = ReactiveCommand.Create(recipeGrid.ToggleOrientation);

		PlcTake = new PlcRecipeTake(coordinator, recipeFile, scheduler, logger);
		var isTakeReading = PlcTake.WhenAnyValue(x => x.IsReading);

		PlcLink = new PlcLinkViewModel(coordinator, linkAddress, _syncToggle.AsObservable(), isTakeReading, scheduler)
			.DisposeWith(_disposables);

		_isBusy = isTakeReading
			.ToProperty(this, x => x.IsBusy)
			.DisposeWith(_disposables);

		_isTransposedOrientation = recipeGrid
			.WhenAnyValue(x => x.Orientation)
			.Select(orientation => orientation == GridOrientation.ColumnsAsSteps)
			.ToProperty(this, x => x.IsTransposedOrientation)
			.DisposeWith(_disposables);

		ToggleSyncCommand.ReportThrownExceptions(MessagePanel, _logger, new LocalizedText(nameof(Resources.SyncToggleFailed)))
			.DisposeWith(_disposables);

		OpenStyleEditorCommand.ReportThrownExceptions(MessagePanel, _logger, new LocalizedText(nameof(Resources.StyleEditorFailed)))
			.DisposeWith(_disposables);

		ExitCommand.ReportThrownExceptions(MessagePanel, _logger, new LocalizedText(nameof(Resources.ExitFailed)))
			.DisposeWith(_disposables);

		ToggleOrientationCommand.ReportThrownExceptions(MessagePanel, _logger, new LocalizedText(nameof(Resources.OrientationToggleFailed)))
			.DisposeWith(_disposables);

		var isDirty = Observable.FromEvent<MutationSignal>(
				handler => coordinator.Mutated += handler,
				handler => coordinator.Mutated -= handler)
			.Select(_ => coordinator.IsDirty)
			.StartWith(coordinator.IsDirty);

		_windowTitle = Observable.CombineLatest(
				recipeFile.WhenAnyValue(x => x.CurrentFilePath),
				recipeFile.WhenAnyValue(x => x.IsTakenFromPlc),
				isDirty,
				plcMonitor.WhenAnyValue(x => x.IsRecipeActive),
				BuildWindowTitle)
			.ToProperty(this, x => x.WindowTitle)
			.DisposeWith(_disposables);

		_coordinator.Mutated += OnCoordinatorMutated;
		_disposables.Add(Disposable.Create(() => _coordinator.Mutated -= OnCoordinatorMutated));

		_coordinator.PlcStateChanged
			.Subscribe(
				_ => Guarded(new LocalizedText(nameof(Resources.PlcStateUpdateFailed)), RaiseConnectionStateProperties),
				OnSubscriptionError(new LocalizedText(nameof(Resources.PlcStateUpdateFailed))))
			.DisposeWith(_disposables);

		_coordinator.PlcRecipeConflictDetected
			.Subscribe(
				conflict => Guarded(
					new LocalizedText(nameof(Resources.PlcConflictHandlingFailed)),
					() => _ = HandleConflictAsync(conflict)),
				OnSubscriptionError(new LocalizedText(nameof(Resources.PlcConflictHandlingFailed))))
			.DisposeWith(_disposables);
	}

	public Interaction<GridStyleEditorViewModel, Unit> ShowStyleEditorInteraction { get; }

	// Result: null = closed without a choice, true = keep local, false = load from PLC.
	internal Interaction<PlcConflictDialogViewModel, bool?> ResolveConflictInteraction { get; }

	public Interaction<Unit, Unit> RequestCloseInteraction { get; }

	public IRecipeGridSurface RecipeGrid { get; }

	public RecipeCommandsViewModel RecipeCommands { get; }

	public ClipboardViewModel Clipboard { get; }

	public RecipeFileViewModel RecipeFile { get; }

	public MessagePanelViewModel MessagePanel { get; }

	public PlcMonitorViewModel PlcMonitor { get; }

	public PlcLinkViewModel PlcLink { get; }

	public PlcRecipeTake PlcTake { get; }

	public ReactiveCommand<Unit, Unit> ExitCommand { get; }

	public ReactiveCommand<Unit, Unit> ToggleSyncCommand { get; }

	public ReactiveCommand<Unit, Unit> OpenStyleEditorCommand { get; }

	public ReactiveCommand<Unit, Unit> ToggleToolBarCommand { get; }

	public ReactiveCommand<Unit, Unit> ToggleOrientationCommand { get; }

	public bool IsTransposedOrientation => _isTransposedOrientation.Value;

	public bool IsToolBarVisible
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	} = true;

	public string WindowTitle => _windowTitle.Value;

	/// <summary>The busy look: the window takes no pointer or key input and shows a wait cursor.</summary>
	public bool IsBusy => _isBusy.Value;

	public bool IsDirty => _coordinator.IsDirty;
	public bool CanUndo => _coordinator.CanUndo;
	public bool CanRedo => _coordinator.CanRedo;

	public bool IsSyncEnabled => _coordinator.IsSyncEnabled;

	public void Dispose()
	{
		_disposables.Dispose();
		_syncToggle.OnCompleted();
		GC.SuppressFinalize(this);
	}

	public void Initialize()
	{
		RecipeGrid.Initialize();
		RaiseAllStateProperties();
	}

	private void ExecuteToggleToolBar()
	{
		IsToolBarVisible = !IsToolBarVisible;
	}

	// Closing routes through the window handler so MainWindow.OnWindowClosing runs its dirty-close guard.
	private async Task RequestCloseAsync()
	{
		await RequestCloseInteraction.Handle(Unit.Default);
	}

	private async Task ExecuteOpenStyleEditorAsync()
	{
		var viewModel = _gridStyleEditorViewModelFactory();
		await viewModel.LoadAsync();

		await ShowStyleEditorInteraction.Handle(viewModel);
	}

	/// <summary>
	/// The direction is the one the switch showed at the press: an app turn-off in progress has already cleared the
	/// sync flag, and reading it would turn a press to turn off into a turn-on.
	/// </summary>
	private async Task ExecuteToggleSyncAsync()
	{
		var isDisabling = _isSyncShownEnabled;
		_syncToggle.OnNext(isDisabling ? SyncToggleDirection.Disabling : SyncToggleDirection.Enabling);
		try
		{
			if (isDisabling)
			{
				await _coordinator.DisableSync();
			}
			else
			{
				var result = await _coordinator.EnableSync();

				if (result.IsFailed)
				{
					MessagePanel.ReportFailure(result);
				}
			}
		}
		finally
		{
			_syncToggle.OnNext(SyncToggleDirection.None);
		}

		RaiseConnectionStateProperties();
	}

	/// <summary>
	/// Every way out of the dialog ends the conflict: closing it without a choice, or failing to show it, turns sync
	/// off, and a throw during the take counts as a dialog that could not be shown. Cancel in the take prompt shows
	/// the dialog again. Core reports each turn-off reason, a failed take check included.
	/// </summary>
	internal async Task HandleConflictAsync(PlcRecipeConflict conflict)
	{
		PlcConflictAnswer answer;
		try
		{
			bool? keepLocal;
			do
			{
				keepLocal = await ResolveConflictInteraction.Handle(
					new PlcConflictDialogViewModel(conflict.Local.StepCount, conflict.Plc.StepCount));
			}
			while (keepLocal is false && !await PlcTake.RunAsync(conflict.ComparisonId));

			if (keepLocal is false)
			{
				return;
			}

			answer = keepLocal is true ? PlcConflictAnswer.KeepLocal : PlcConflictAnswer.Dismissed;
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "Unexpected error while showing the PLC conflict dialog or taking the PLC recipe");
			answer = PlcConflictAnswer.DialogShowFailed;
		}

		// The conflict callback runs fire-and-forget, so a throw in the post-dialog resolution would
		// fault the discarded task and surface only through the nondeterministic TaskScheduler hook.
		Guarded(
			new LocalizedText(nameof(Resources.PlcConflictResolutionFailed)),
			() => _coordinator.ResolveConflict(conflict.ComparisonId, answer));
	}

	private void OnCoordinatorMutated(MutationSignal signal)
	{
		_ = signal;
		RaiseAllStateProperties();
	}

	internal Action<Exception> OnSubscriptionError(LocalizedText context)
	{
		return ex => ExceptionReporter.ReportAndLog(MessagePanel, _logger, context, ex);
	}

	// A throw inside a subscription's onNext body is NOT routed to onError: Rx disposes the
	// subscription and rethrows up the pipeline (fatal for a dispatcher-scheduled tick). Wrapping
	// the body here contains it on the same report + log path as a source-observable error.
	internal void Guarded(LocalizedText context, Action body)
	{
		try
		{
			body();
		}
		catch (Exception ex)
		{
			ExceptionReporter.ReportAndLog(MessagePanel, _logger, context, ex);
		}
	}

	private void RaiseAllStateProperties()
	{
		this.RaisePropertyChanged(nameof(IsDirty));
		this.RaisePropertyChanged(nameof(CanUndo));
		this.RaisePropertyChanged(nameof(CanRedo));
		RaiseConnectionStateProperties();
	}

	private void RaiseConnectionStateProperties()
	{
		_isSyncShownEnabled = _coordinator.IsSyncEnabled;
		this.RaisePropertyChanged(nameof(IsSyncEnabled));
	}

	private static string BuildWindowTitle(string? filePath, bool isTakenFromPlc, bool isDirty, bool isRecipeActive)
	{
		var fileName = filePath is not null
			? Path.GetFileNameWithoutExtension(filePath)
			: isTakenFromPlc
			? Resources.WindowTitlePlcRecipe
			: Resources.WindowTitleNewRecipe;
		var dirtyIndicator = isDirty ? " *" : "";
		var runningIndicator = isRecipeActive ? Resources.WindowTitleRunningSuffix : "";

		return $"SemiStep - {fileName}{dirtyIndicator}{runningIndicator}";
	}
}
