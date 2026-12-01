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
using SemiStep.UI.ShutdownService;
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
		PlcLifecycleManager plc,
		ActiveRecipeGridSurface recipeGrid,
		RecipeCommandsViewModel recipeCommands,
		ClipboardViewModel clipboard,
		RecipeFileViewModel recipeFile,
		MessagePanelViewModel messagePanel,
		PlcMonitorViewModel plcMonitor,
		PlcLinkAddress linkAddress,
		AppFlows appFlows,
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
		AppFlows = appFlows;

		ShowStyleEditorInteraction = new Interaction<GridStyleEditorViewModel, Unit>();
		RequestCloseInteraction = new Interaction<Unit, Unit>();

		ExitCommand = ReactiveCommand.CreateFromTask(RequestCloseAsync);
		ToggleSyncCommand = ReactiveCommand.CreateFromTask(ExecuteToggleSyncAsync);
		OpenStyleEditorCommand = ReactiveCommand.CreateFromTask(ExecuteOpenStyleEditorAsync);
		ToggleToolBarCommand = ReactiveCommand.Create(ExecuteToggleToolBar);
		ToggleOrientationCommand = ReactiveCommand.Create(recipeGrid.ToggleOrientation);

		PlcTake = new PlcRecipeTake(coordinator, plc, recipeFile, scheduler, logger);
		ConflictFlow = new PlcConflictFlow(coordinator, plc, appFlows, PlcTake, messagePanel, logger)
			.DisposeWith(_disposables);
		PlcExit = new PlcExitCheck(coordinator, appFlows, scheduler, logger);
		Exit = new ExitFlow(appFlows, recipeFile, PlcExit);
		var isTakeReading = PlcTake.WhenAnyValue(x => x.IsReading);
		var isExitSending = PlcExit.WhenAnyValue(x => x.IsSending);

		PlcLink = new PlcLinkViewModel(
				coordinator,
				linkAddress,
				_syncToggle.AsObservable(),
				isTakeReading,
				isExitSending,
				scheduler)
			.DisposeWith(_disposables);

		_isBusy = isTakeReading
			.CombineLatest(isExitSending, (isReading, isSending) => isReading || isSending)
			.ToProperty(this, x => x.IsBusy)
			.DisposeWith(_disposables);

		_isTransposedOrientation = recipeGrid
			.WhenAnyValue(x => x.Orientation)
			.Select(orientation => orientation == GridOrientation.ColumnsAsSteps)
			.ToProperty(this, x => x.IsTransposedOrientation)
			.DisposeWith(_disposables);

		ToggleSyncCommand
			.ReportThrownExceptions(MessagePanel, _logger, new LocalizedText(nameof(Resources.SyncToggleFailed)))
			.DisposeWith(_disposables);

		OpenStyleEditorCommand
			.ReportThrownExceptions(MessagePanel, _logger, new LocalizedText(nameof(Resources.StyleEditorFailed)))
			.DisposeWith(_disposables);

		ExitCommand
			.ReportThrownExceptions(MessagePanel, _logger, new LocalizedText(nameof(Resources.ExitFailed)))
			.DisposeWith(_disposables);

		ToggleOrientationCommand
			.ReportThrownExceptions(MessagePanel, _logger, new LocalizedText(nameof(Resources.OrientationToggleFailed)))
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
	}

	public Interaction<GridStyleEditorViewModel, Unit> ShowStyleEditorInteraction { get; }

	public Interaction<Unit, Unit> RequestCloseInteraction { get; }

	public IRecipeGridSurface RecipeGrid { get; }

	public RecipeCommandsViewModel RecipeCommands { get; }

	public ClipboardViewModel Clipboard { get; }

	public RecipeFileViewModel RecipeFile { get; }

	public MessagePanelViewModel MessagePanel { get; }

	public PlcMonitorViewModel PlcMonitor { get; }

	public PlcLinkViewModel PlcLink { get; }

	public PlcRecipeTake PlcTake { get; }

	public PlcConflictFlow ConflictFlow { get; }

	public PlcExitCheck PlcExit { get; }

	public ExitFlow Exit { get; }

	public AppFlows AppFlows { get; }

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
		using var flow = AppFlows.Begin();
		var viewModel = _gridStyleEditorViewModelFactory();
		await viewModel.LoadAsync();

		using (AppFlows.ShowDialog())
		{
			await ShowStyleEditorInteraction.Handle(viewModel);
		}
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

	private void OnCoordinatorMutated(MutationSignal signal)
	{
		_ = signal;
		RaiseAllStateProperties();
	}

	internal Action<Exception> OnSubscriptionError(LocalizedText context)
	{
		return ex => ReportAndLog(context, ex);
	}

	internal void ReportAndLog(LocalizedText context, Exception exception)
	{
		ExceptionReporter.ReportAndLog(MessagePanel, _logger, context, exception);
	}

	internal void Guarded(LocalizedText context, Action body)
	{
		ExceptionReporter.Guard(MessagePanel, _logger, context, body);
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
