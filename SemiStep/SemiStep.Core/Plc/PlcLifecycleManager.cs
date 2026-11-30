using FluentResults;

using Microsoft.Extensions.Logging;

using SemiStep.Core.Plc.Configuration;
using SemiStep.Core.Plc.S7.Serialization;
using SemiStep.Core.Plc.State;
using SemiStep.Core.Plc.Sync.Ownership;
using SemiStep.Core.Recipes;

namespace SemiStep.Core.Plc;

/// <summary>
/// The PLC facade the UI talks to. Sync on and off live in <see cref="PlcSyncSwitch"/>, the reconnect comparison in
/// <see cref="PlcReconnectComparison"/>, the answers to its offers in <see cref="PlcComparisonAnswers"/>, and the
/// write pause they end in <see cref="IPlcSyncService"/>.
/// </summary>
public sealed class PlcLifecycleManager : IDisposable
{
	internal const string SyncEnableCancelledMessage = PlcSyncSwitch.SyncEnableCancelledMessage;
	internal const string ReconciliationStartedMessage = PlcReconnectComparison.StartedMessage;
	internal const string ReconciliationOutcomePrefix = PlcReconciliationLog.OutcomePrefix;
	internal const int FailedComparisonLimit = PlcComparisonState.FailedComparisonLimit;

	private readonly RecipeSession _session;
	private readonly IS7Connection _connection;
	private readonly IS7ExecutionStream _executionStream;
	private readonly IPlcSyncService _syncService;
	private readonly ILogger<PlcLifecycleManager> _logger;
	private readonly CancellationTokenSource _lifetimeCts = new();
	private readonly PlcComparisonState _comparisonState = new();
	private readonly PlcSyncSwitch _syncSwitch;
	private readonly PlcConflictNotifier _conflictNotifier;
	private readonly PlcReconnectTake _reconnectTake;
	private readonly PlcReconnectComparison _comparison;
	private readonly PlcComparisonAnswers _answers;
	private Action<PlcConnectionState>? _connectionStateHandler;
	private bool _initialized;

	// Written by Dispose (UI or teardown thread), read by the S7 connection callback; Interlocked.
	private int _disposed;

	public PlcLifecycleManager(
		RecipeSession session,
		IS7Connection connection,
		IS7Reader reader,
		IS7ExecutionStream executionStream,
		IPlcSyncService syncService,
		IPlcSyncOwnership syncOwnership,
		RecipeMetadataRegistry recipeMetadataRegistry,
		ILogger<PlcLifecycleManager> logger)
	{
		_session = session;
		_connection = connection;
		_executionStream = executionStream;
		_syncService = syncService;
		_logger = logger;

		var lifetime = _lifetimeCts.Token;
		var recipeConverter = new RecipeConverter(recipeMetadataRegistry);
		_syncSwitch = new PlcSyncSwitch(
			connection,
			reader,
			syncService,
			syncOwnership,
			_comparisonState,
			logger,
			lifetime);
		_conflictNotifier = new PlcConflictNotifier(_comparisonState, _syncSwitch, logger);
		_reconnectTake = new PlcReconnectTake(_comparisonState, _syncSwitch, logger);
		_comparison = new PlcReconnectComparison(
			session,
			connection,
			reader,
			syncService,
			_comparisonState,
			_syncSwitch,
			_conflictNotifier,
			_reconnectTake,
			recipeConverter,
			logger,
			lifetime);
		_answers = new PlcComparisonAnswers(
			session,
			connection,
			reader,
			syncService,
			_comparisonState,
			_syncSwitch,
			_conflictNotifier,
			recipeConverter,
			logger);
	}

	public bool IsSyncEnabled => _syncService.IsSyncEnabled;
	public bool IsConnected => _connection.IsConnected;
	public bool IsRecipeActive => _executionStream.IsRecipeActive;
	public IObservable<PlcExecutionInfo> ExecutionState => _executionStream.ExecutionState;

	public PlcSyncStatus SyncStatus => _syncService.Status;
	public DateTimeOffset? LastExchangeTime => _connection.LastExchangeTime;

	/// <inheritdoc cref="IPlcSyncService.IsInSync"/>
	public bool IsInSync => _syncService.IsInSync;

	public PlcSessionSnapshot PlcSnapshot => _syncService.Snapshot;
	public IObservable<PlcSessionSnapshot> PlcState => _syncService.PlcState;

	/// <summary>True from a comparison that found a conflict until it is answered or made stale.</summary>
	public bool IsConflictOpen => _comparisonState.IsConflictOpen;

	/// <summary>Emits on the thread that changed the offer; the current value first.</summary>
	public IObservable<bool> ConflictOpenChanges => _comparisonState.ConflictOpenChanges;

	public IObservable<IError> Faults => _syncService.Faults;

	/// <summary>The reason of each turn-off the app makes by itself, emitted after sync is off.</summary>
	public IObservable<IError> SyncTurnOffs => _syncSwitch.TurnOffs;

	public event Action<PlcRecipeConflict>? PlcRecipeConflictDetected
	{
		add => _conflictNotifier.ConflictDetected += value;
		remove => _conflictNotifier.ConflictDetected -= value;
	}

	private bool IsDisposed => Volatile.Read(ref _disposed) == 1;

	public void Initialize()
	{
		if (_initialized)
		{
			return;
		}

		_initialized = true;
		_connectionStateHandler = OnConnectionStateChanged;
		_connection.StateChanged += _connectionStateHandler;
	}

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) == 1)
		{
			return;
		}

		if (_connectionStateHandler is not null)
		{
			_connection.StateChanged -= _connectionStateHandler;
		}

		_lifetimeCts.Cancel();
		_lifetimeCts.Dispose();
		_syncSwitch.Dispose();
		_comparisonState.Dispose();
	}

	public async Task<Result> EnableSync(PlcConfiguration config)
	{
		var (result, isComparisonDue) = await _syncSwitch.EnableAsync(config);
		if (isComparisonDue)
		{
			_comparison.Start(isFirstConnect: true);
		}

		return result;
	}

	/// <summary>
	/// The lease is released last: until the write in flight and the session end, another instance must not write.
	/// A call while sync is already off does nothing.
	/// </summary>
	public Task DisableSync()
	{
		return _syncSwitch.DisableAsync();
	}

	/// <summary>
	/// Takes the PLC recipe the current comparison offered on reconnect. Returns whether the session recipe was
	/// replaced: false for a stale offer, or for a screen that gained steps or unsaved changes or an app flow in
	/// progress, which gets the conflict instead.
	/// </summary>
	public Result<bool> ApplyRecipeFromPlc(Recipe recipe, bool isAppFlowRunning)
	{
		return _answers.ApplyRecipeFromPlc(recipe, isAppFlowRunning);
	}

	/// <summary>
	/// Compares again once the app flow a conflict waited for has ended, against the current screen recipe. A conflict
	/// a link drop or sync off made stale starts nothing.
	/// </summary>
	public void CompareAgain(long conflictComparisonId)
	{
		_comparison.StartAgain(conflictComparisonId);
	}

	/// <summary>
	/// Registers the callback invoked by the reconnect-reconciliation path when an empty
	/// local recipe is replaced with the recipe read from the PLC. The callback owns
	/// the UI-thread marshalling and mutation-signal dispatch so the grid and dependent
	/// view-models refresh; the lifecycle manager only knows when an apply should occur.
	/// </summary>
	public void RegisterReconnectApplyCallback(Func<Recipe, Task<Result>> callback)
	{
		_reconnectTake.RegisterApplyCallback(callback);
	}

	/// <summary>Writes the screen recipe now; see <see cref="IPlcSyncService.SendNowAsync"/>. UI thread only.</summary>
	public Task<Result> SendRecipeNowAsync(CancellationToken ct)
	{
		return _syncService.SendNowAsync(_session.Current, ct);
	}

	/// <summary>Ends the conflict of <paramref name="comparisonId"/>; an answer to a stale conflict changes nothing.</summary>
	public void ResolveConflict(long comparisonId, PlcConflictAnswer answer)
	{
		_answers.ResolveConflict(comparisonId, answer);
	}

	/// <summary>False once a link drop, a newer comparison or sync off made the conflict stale, or it ended.</summary>
	public bool IsConflictCurrent(long comparisonId)
	{
		return _answers.IsConflictCurrent(comparisonId);
	}

	/// <summary>Reads the PLC recipe again for a conflict take; a recipe that is not committed reads as empty.</summary>
	public Task<Result<Recipe>> ReadRecipeForTakeAsync(CancellationToken ct)
	{
		return _answers.ReadForTakeAsync(ct);
	}

	/// <summary>
	/// Ends the conflict of <paramref name="comparisonId"/> with the recipe <see cref="ReadRecipeForTakeAsync"/>
	/// returned: takes it, writes the screen recipe when the PLC holds none, or declares link loss on a failed read.
	/// </summary>
	public Result<PlcTakeOutcome> TakeConflictRecipe(long comparisonId, Recipe screenRecipe, Result<Recipe> read)
	{
		return _answers.TakeConflictRecipe(comparisonId, screenRecipe, read);
	}

	private void OnConnectionStateChanged(PlcConnectionState state)
	{
		_syncService.UpdateConnectionState(state);

		if (state == PlcConnectionState.Disconnected)
		{
			_comparison.OnLinkLost();
		}
		else if (state == PlcConnectionState.Connected && _syncService.IsSyncEnabled)
		{
			if (IsDisposed)
			{
				_logger.LogWarning(
					"PLC reconciliation dropped: the lifecycle manager was disposed while the connection "
					+ "state change was in flight.");
				return;
			}

			_comparison.Start(isFirstConnect: false);
		}
	}
}
