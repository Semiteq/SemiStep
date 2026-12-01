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

using SemiStep.UI.Localization;
using SemiStep.UI.MessageService;

namespace SemiStep.UI.Coordinator;

/// <summary>
/// The UI side of the PLC: sync on and off, conflict answers, the take entry points, and the PLC streams re-published
/// on the UI thread. A take that replaces the session recipe reports it to <see cref="RecipeCoordinator"/>.
/// </summary>
public sealed class PlcUiAdapter : IDisposable
{
	private readonly PlcLifecycleManager _plc;
	private readonly RecipeCoordinator _coordinator;
	private readonly AppConfiguration _appConfiguration;
	private readonly AppFlows _appFlows;
	private readonly MessagePanelViewModel _messagePanel;
	private readonly ILogger<PlcUiAdapter> _logger;
	private readonly Lock _disposeLock = new();
	private readonly Subject<PlcRecipeConflict> _plcRecipeConflictDetected = new();
	private readonly Subject<PlcSessionSnapshot> _plcStateChanged = new();
	private PlcConnectionState _connectionState = PlcConnectionState.Disconnected;
	private bool _disposed;
	private bool _initialized;
	private bool _isLinkLossExplainedByTake;
	private IDisposable? _plcFaultsSubscription;
	private IDisposable? _plcStateSubscription;
	private IDisposable? _syncTurnOffsSubscription;

	public PlcUiAdapter(
		PlcLifecycleManager plc,
		RecipeCoordinator coordinator,
		AppConfiguration appConfiguration,
		AppFlows appFlows,
		MessagePanelViewModel messagePanel,
		ILogger<PlcUiAdapter> logger)
	{
		_plc = plc;
		_coordinator = coordinator;
		_appConfiguration = appConfiguration;
		_appFlows = appFlows;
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
	}

	// PlcRecipeConflictDetected, PlcStateChanged, PlcConflictOpenChanges and ExecutionState hop to
	// MainThreadScheduler once and are shared via Publish().RefCount(); subscribers add no ObserveOn.
	public IObservable<PlcRecipeConflict> PlcRecipeConflictDetected { get; }
	public IObservable<PlcSessionSnapshot> PlcStateChanged { get; }
	public IObservable<bool> PlcConflictOpenChanges { get; }
	public IObservable<PlcExecutionInfo> ExecutionState { get; }

	public bool IsConnected => _plc.IsConnected;
	public bool IsRecipeActive => _plc.IsRecipeActive;
	public bool IsSyncEnabled => _plc.IsSyncEnabled;
	public PlcSessionSnapshot PlcSnapshot => _plc.PlcSnapshot;
	public bool IsPlcConflictOpen => _plc.IsConflictOpen;
	public bool IsPlcInSync => _plc.IsInSync;
	public DateTimeOffset? LastExchangeTime => _plc.LastExchangeTime;

	public PlcUiAdapter Initialize()
	{
		if (_initialized)
		{
			throw new InvalidOperationException("PlcUiAdapter has already been initialized.");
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

			_plcRecipeConflictDetected.Dispose();
			_plcStateChanged.Dispose();
		}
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

	public bool IsConflictCurrent(long comparisonId)
	{
		return _plc.IsConflictCurrent(comparisonId);
	}

	public Task<Result> SendRecipeToPlcNowAsync(CancellationToken ct)
	{
		_logger.LogInformation("PLC recipe send requested at exit");
		return _plc.SendRecipeNowAsync(ct);
	}

	/// <summary>
	/// Compares again against the current screen recipe once the app flow a conflict waited for has ended.
	/// </summary>
	public void CompareAgain(long conflictComparisonId)
	{
		_logger.LogInformation("PLC conflict {ComparisonId} compares again after an app flow", conflictComparisonId);
		_plc.CompareAgain(conflictComparisonId);
	}

	public Task<Result<Recipe>> ReadRecipeForTakeAsync(CancellationToken ct)
	{
		return _plc.ReadRecipeForTakeAsync(ct);
	}

	/// <summary>
	/// The conflict take after its read. A failed read is reported here; a take whose check fails turns sync off, and
	/// Core reports that reason.
	/// </summary>
	public Result<PlcTakeOutcome> TakeConflictRecipe(long comparisonId, Recipe screenRecipe, Result<Recipe> read)
	{
		_logger.LogInformation("PLC recipe conflict take: Comparison={ComparisonId}", comparisonId);

		var result = _plc.TakeConflictRecipe(comparisonId, screenRecipe, read);
		var isReplaced = result.IsSuccess && result.Value == PlcTakeOutcome.Replaced;
		if (result.Errors.OfType<PlcTakeReadFailedError>().FirstOrDefault() is { } readFailed)
		{
			_isLinkLossExplainedByTake = readFailed.IsLinkLossDeclared;
			_messagePanel.ReportFailure(result);
		}
		else if (result.IsFailed)
		{
			_logger.LogWarning("PLC recipe conflict take failed: {Errors}", result.FormatErrors());
		}
		else if (!isReplaced)
		{
			_messagePanel.ReportWarnings(result);
		}

		_coordinator.CompletePlcTake(isReplaced);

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
				_coordinator.CompletePlcTake(isRecipeReplaced: false);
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
				_coordinator.CurrentRecipe.StepCount);

			_coordinator.CompletePlcTake(isRecipeReplaced: true);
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

	private void OnPlcStateChanged(PlcSessionSnapshot snapshot)
	{
		RunUnlessDisposed(() =>
		{
			LogPlcStateChange(snapshot);

			if (snapshot.ConnectionState == PlcConnectionState.Connected
				&& _connectionState != PlcConnectionState.Connected)
			{
				_isLinkLossExplainedByTake = false;
			}

			_connectionState = snapshot.ConnectionState;

			if (snapshot.IsSyncEnabled)
			{
				_messagePanel.ClearSyncTurnedOff();
			}

			_plcStateChanged.OnNext(snapshot);
		});
	}

	private void OnPlcFault(IError error)
	{
		RunUnlessDisposed(() =>
		{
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
		});
	}

	/// <summary>The reason stays in the panel until sync is turned on again.</summary>
	private void OnSyncTurnedOff(IError reason)
	{
		RunUnlessDisposed(() =>
		{
			_logger.LogWarning("PLC sync turned off: {Reason}", reason.Message);
			_messagePanel.ReportSyncTurnedOff(ReasonLocalizer.Localize(reason));
		});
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
		RunUnlessDisposed(() => _plcRecipeConflictDetected.OnNext(conflict));
	}

	/// <summary>Runs the body under the dispose lock, so Dispose cannot complete the subjects it writes to.</summary>
	private void RunUnlessDisposed(Action body)
	{
		lock (_disposeLock)
		{
			if (_disposed)
			{
				return;
			}

			body();
		}
	}
}
