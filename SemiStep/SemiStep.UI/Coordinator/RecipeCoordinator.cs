using System.Reactive.Linq;
using System.Reactive.Subjects;

using Avalonia.Threading;

using FluentResults;

using Microsoft.Extensions.Logging;

using ReactiveUI;

using SemiStep.Core.Configuration;
using SemiStep.Core.Plc;
using SemiStep.Core.Plc.State;
using SemiStep.Core.Plc.Sync;
using SemiStep.Core.Recipes;
using SemiStep.Core.Recipes.Import;

using SemiStep.UI.Localization;
using SemiStep.UI.MessageService;

namespace SemiStep.UI.Coordinator;

public sealed class RecipeCoordinator : IDisposable
{
	private readonly AppConfiguration _appConfiguration;
	private readonly AppFlows _appFlows;
	private readonly IDisposable _canEditRecipeConnection;
	private readonly CsvService _csvService;
	private readonly Lock _disposeLock = new();
	private readonly ILogger<RecipeCoordinator> _logger;
	private readonly MessagePanelViewModel _messagePanel;
	private readonly PlcLifecycleManager _plc;
	private readonly Subject<PlcRecipeConflict> _plcRecipeConflictDetected = new();
	private readonly Subject<PlcSessionSnapshot> _plcStateChanged = new();
	private readonly RecipeMetadataRegistry _recipeMetadataRegistry;
	private readonly RecipeSession _session;
	private PlcConnectionState _connectionState = PlcConnectionState.Disconnected;
	private bool _disposed;
	private bool _initialized;
	private bool _isLinkLossExplainedByTake;
	private IDisposable? _plcFaultsSubscription;
	private IDisposable? _plcStateSubscription;
	private IDisposable? _syncTurnOffsSubscription;

	public RecipeCoordinator(
		RecipeSession session,
		PlcLifecycleManager plc,
		CsvService csvService,
		AppConfiguration appConfiguration,
		RecipeMetadataRegistry recipeMetadataRegistry,
		AppFlows appFlows,
		MessagePanelViewModel messagePanel,
		ILogger<RecipeCoordinator> logger)
	{
		_session = session;
		_plc = plc;
		_csvService = csvService;
		_appConfiguration = appConfiguration;
		_appFlows = appFlows;
		_recipeMetadataRegistry = recipeMetadataRegistry;
		_messagePanel = messagePanel;
		_logger = logger;

		ExecutionState = _plc.ExecutionState
			.ObserveOn(RxSchedulers.MainThreadScheduler)
			.Publish()
			.RefCount();
		PlcStateChanged = _plcStateChanged
			.ObserveOn(RxSchedulers.MainThreadScheduler)
			.Publish()
			.RefCount();
		PlcRecipeConflictDetected = _plcRecipeConflictDetected
			.ObserveOn(RxSchedulers.MainThreadScheduler)
			.Publish()
			.RefCount();
		PlcConflictOpenChanges = _plc.ConflictOpenChanges
			.ObserveOn(RxSchedulers.MainThreadScheduler)
			.Publish()
			.RefCount();

		var canEditConnectable = ExecutionState
			.Select(info => !info.RecipeActive)
			.StartWith(!IsRecipeActive)
			.DistinctUntilChanged()
			.Replay(1);
		_canEditRecipeConnection = canEditConnectable.Connect();
		CanEditRecipe = canEditConnectable;
	}

	// PlcRecipeConflictDetected, PlcStateChanged, PlcConflictOpenChanges and ExecutionState hop to
	// MainThreadScheduler once and are shared via Publish().RefCount(); subscribers add no ObserveOn.
	public IObservable<PlcRecipeConflict> PlcRecipeConflictDetected { get; }
	public IObservable<PlcSessionSnapshot> PlcStateChanged { get; }
	public IObservable<bool> PlcConflictOpenChanges { get; }
	public IObservable<PlcExecutionInfo> ExecutionState { get; }

	public IObservable<bool> CanEditRecipe { get; }

	public event Action<MutationSignal>? Mutated;

	/// <summary>The session recipe was replaced by the PLC recipe, by a conflict take or a reconnect take.</summary>
	public event Action? PlcRecipeTaken;

	public Recipe CurrentRecipe => _session.Current;

	public RecipeSnapshot Snapshot => _session.Snapshot.IsSuccess
		? _session.Snapshot.Value
		: RecipeSnapshot.Empty;

	public bool IsDirty => _session.IsDirty;
	public bool CanUndo => _session.CanUndo;
	public bool CanRedo => _session.CanRedo;

	public bool IsConnected => _plc.IsConnected;
	public bool IsConnecting => _connectionState == PlcConnectionState.Connecting;
	public bool IsRecipeActive => _plc.IsRecipeActive;
	public bool IsSyncEnabled => _plc.IsSyncEnabled;
	public PlcSessionSnapshot PlcSnapshot => _plc.PlcSnapshot;
	public bool IsPlcConflictOpen => _plc.IsConflictOpen;
	public bool IsPlcInSync => _plc.IsInSync;
	public DateTimeOffset? LastExchangeTime => _plc.LastExchangeTime;

	public RecipeCoordinator Initialize()
	{
		if (_initialized)
		{
			throw new InvalidOperationException("RecipeCoordinator has already been initialized.");
		}

		_plc.PlcRecipeConflictDetected += OnPlcRecipeConflictDetected;
		_plc.ReconnectRecipeAvailable += OnReconnectRecipeAvailable;

		try
		{
			_plcStateSubscription = _plc.PlcState
				.ObserveOn(RxSchedulers.MainThreadScheduler)
				.Subscribe(OnPlcStateChanged, OnPlcStreamError);

			_plcFaultsSubscription = _plc.Faults
				.ObserveOn(RxSchedulers.MainThreadScheduler)
				.Subscribe(OnPlcFault, OnPlcStreamError);

			_syncTurnOffsSubscription = _plc.SyncTurnOffs
				.ObserveOn(RxSchedulers.MainThreadScheduler)
				.Subscribe(OnSyncTurnedOff, OnPlcStreamError);
		}
		catch
		{
			_plc.PlcRecipeConflictDetected -= OnPlcRecipeConflictDetected;
			_plc.ReconnectRecipeAvailable -= OnReconnectRecipeAvailable;
			throw;
		}

		_initialized = true;

		return this;
	}

	public void Dispose()
	{
		lock (_disposeLock)
		{
			if (_disposed)
			{
				return;
			}

			_disposed = true;

			_plc.PlcRecipeConflictDetected -= OnPlcRecipeConflictDetected;
			_plc.ReconnectRecipeAvailable -= OnReconnectRecipeAvailable;

			_plcStateSubscription?.Dispose();
			_plcFaultsSubscription?.Dispose();
			_syncTurnOffsSubscription?.Dispose();
			_canEditRecipeConnection.Dispose();

			_plcRecipeConflictDetected.Dispose();
			_plcStateChanged.Dispose();
		}
	}

	public int GetDefaultActionId()
	{
		return _recipeMetadataRegistry.GetAllActions() is [var firstAction, ..]
			? firstAction.Id
			: throw new InvalidOperationException("No actions are defined in the configuration.");
	}

	public async Task<Result> EnableSync()
	{
		_logger.LogInformation("PLC sync enable requested");
		var result = await _plc.EnableSync(_appConfiguration.PlcConfiguration);
		if (result.IsFailed)
		{
			_logger.LogWarning(
				"PLC sync enable failed: {Errors}",
				result.FormatErrors());
		}
		else
		{
			_logger.LogInformation("PLC sync enabled");
		}

		return result;
	}

	public async Task DisableSync()
	{
		_logger.LogInformation("PLC sync disable requested");
		await _plc.DisableSync();
		_logger.LogInformation("PLC sync disabled");
	}

	/// <summary>
	/// An answer that turns sync off is reported by Core on <see cref="PlcLifecycleManager.SyncTurnOffs"/>.
	/// </summary>
	public void ResolveConflict(long comparisonId, PlcConflictAnswer answer)
	{
		_logger.LogInformation(
			"PLC recipe conflict resolution: Comparison={ComparisonId}, Answer={Answer}",
			comparisonId,
			answer);

		_plc.ResolveConflict(comparisonId, answer);
	}

	public Task<Result<Recipe>> ReadRecipeForTakeAsync(CancellationToken ct)
	{
		return _plc.ReadRecipeForTakeAsync(ct);
	}

	public Task<Result> SendRecipeToPlcNowAsync(CancellationToken ct)
	{
		_logger.LogInformation("PLC recipe send requested at exit");
		return _plc.SendRecipeNowAsync(ct);
	}

	public bool IsConflictCurrent(long comparisonId)
	{
		return _plc.IsConflictCurrent(comparisonId);
	}

	/// <summary>
	/// Compares again against the current screen recipe once the app flow a conflict waited for has ended.
	/// </summary>
	public void CompareAgain(long conflictComparisonId)
	{
		_logger.LogInformation("PLC conflict {ComparisonId} compares again after an app flow", conflictComparisonId);
		_plc.CompareAgain(conflictComparisonId);
	}

	/// <summary>
	/// The conflict take after its read. A failed read is reported here; a take whose check fails turns sync off, and
	/// Core reports that reason.
	/// </summary>
	public Result<PlcTakeOutcome> TakeConflictRecipe(long comparisonId, Recipe screenRecipe, Result<Recipe> read)
	{
		_logger.LogInformation("PLC recipe conflict take: Comparison={ComparisonId}", comparisonId);

		var result = _plc.TakeConflictRecipe(comparisonId, screenRecipe, read);
		if (result.Errors.OfType<PlcTakeReadFailedError>().FirstOrDefault() is { } readFailed)
		{
			_isLinkLossExplainedByTake = readFailed.IsLinkLossDeclared;
			_messagePanel.ReportFailure(result);
		}
		else if (result.IsFailed)
		{
			_logger.LogWarning("PLC recipe conflict take failed: {Errors}", result.FormatErrors());
		}
		else if (result.Value == PlcTakeOutcome.Replaced)
		{
			CompleteTake();
		}
		else
		{
			_messagePanel.ReportWarnings(result);
		}

		RebuildMessagePanel();

		return result;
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

		// Carry only the CSV load-integrity warning through the return. The structural
		// analysis reasons already surface via RebuildMessagePanel -> RefreshReasons, so
		// merging them here would double-count and hide the load warning behind the same
		// Warning type the viewmodel inspects.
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

	/// <summary>Raised on the comparison thread; the take checks the screen again on the UI thread.</summary>
	private void OnReconnectRecipeAvailable(Recipe recipe)
	{
		Dispatcher.UIThread.Post(() => ApplyReconnectPlcRecipe(recipe));
	}

	/// <summary>A save runs inside an app flow, so a take during a save waits as a conflict.</summary>
	private void ApplyReconnectPlcRecipe(Recipe recipe)
	{
		lock (_disposeLock)
		{
			if (_disposed)
			{
				return;
			}
		}

		try
		{
			var applyResult = _plc.ApplyRecipeFromPlc(recipe, isAppFlowRunning: !_appFlows.IsIdle);
			if (applyResult.IsFailed)
			{
				// Core turns sync off and reports the reason on Faults.
				RebuildMessagePanel();
				_logger.LogWarning(
					"Reconnect reconciliation failed to apply PLC recipe: {Errors}",
					applyResult.FormatErrors());
				return;
			}

			if (!applyResult.Value)
			{
				return;
			}

			_logger.LogInformation(
				"Reconnect reconciliation applied PLC recipe: {StepCount} steps",
				_session.Current.StepCount);

			CompleteTake();
			RebuildMessagePanel();
		}
		catch (Exception ex)
		{
			_plc.AbandonReconnectRecipe(recipe, new ExceptionalError(ex));
			ExceptionReporter.ReportAndLog(
				_messagePanel,
				_logger,
				new LocalizedText(nameof(Resources.PlcRecipeTakeFailed)),
				ex);
		}
	}

	private void CompleteTake()
	{
		DispatchMutation(new MutationSignal.RecipeReplaced());
		PlcRecipeTaken?.Invoke();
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

	private void OnPlcStateChanged(PlcSessionSnapshot snapshot)
	{
		lock (_disposeLock)
		{
			if (_disposed)
			{
				return;
			}

			LogPlcStateChange(snapshot);

			if (snapshot.ConnectionState == PlcConnectionState.Connected
				&& _connectionState != PlcConnectionState.Connected)
			{
				_isLinkLossExplainedByTake = false;
			}

			// Cache before the emit: the VM subscriber re-reads IsConnecting synchronously on this
			// snapshot, so assigning after OnNext would surface a value stale by one snapshot.
			_connectionState = snapshot.ConnectionState;

			if (snapshot.IsSyncEnabled)
			{
				_messagePanel.ClearSyncTurnedOff();
			}

			_plcStateChanged.OnNext(snapshot);
		}
	}

	private void OnPlcFault(IError error)
	{
		lock (_disposeLock)
		{
			if (_disposed)
			{
				return;
			}

			if (error is ConnectionLostError && _isLinkLossExplainedByTake)
			{
				_isLinkLossExplainedByTake = false;
				_logger.LogInformation("PLC link loss after a failed take read; the take failure stays in the panel");
				return;
			}

			if (error is RecipeActiveError)
			{
				_logger.LogInformation("PLC sync deferred: {Message}", error.Message);
				_messagePanel.ReportInfo(ReasonLocalizer.Localize(error));
				return;
			}

			_logger.LogWarning("PLC fault: {Message}", error.Message);
			_messagePanel.ReportFailure(error);
		}
	}

	/// <summary>The reason stays in the panel until sync is turned on again.</summary>
	private void OnSyncTurnedOff(IError reason)
	{
		lock (_disposeLock)
		{
			if (_disposed)
			{
				return;
			}

			_logger.LogWarning("PLC sync turned off: {Reason}", reason.Message);
			_messagePanel.ReportSyncTurnedOff(ReasonLocalizer.Localize(reason));
		}
	}

	private void OnPlcStreamError(Exception exception)
	{
		ExceptionReporter.ReportAndLog(
			_messagePanel,
			_logger,
			new LocalizedText(nameof(Resources.PlcFaultReportFailed)),
			exception);
	}

	private void LogPlcStateChange(PlcSessionSnapshot snapshot)
	{
		_logger.LogInformation(
			"PLC state change: Connection={ConnectionState}, SyncStatus={SyncStatus}, SyncEnabled={IsSyncEnabled}, "
			+ "WritePaused={IsWritePaused}, NotWritten={NotWrittenCause}",
			snapshot.ConnectionState,
			snapshot.SyncStatus,
			snapshot.IsSyncEnabled,
			snapshot.IsWritePaused,
			snapshot.NotWrittenCause);
	}

	private void OnPlcRecipeConflictDetected(PlcRecipeConflict conflict)
	{
		lock (_disposeLock)
		{
			if (_disposed)
			{
				return;
			}

			_plcRecipeConflictDetected.OnNext(conflict);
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
