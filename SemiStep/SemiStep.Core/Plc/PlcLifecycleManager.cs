using FluentResults;

using Microsoft.Extensions.Logging;

using SemiStep.Core.Plc.Configuration;
using SemiStep.Core.Plc.S7.Serialization;
using SemiStep.Core.Plc.State;
using SemiStep.Core.Plc.Sync.Ownership;
using SemiStep.Core.Recipes;

namespace SemiStep.Core.Plc;

/// <summary>
/// The PLC facade the UI talks to; it forwards each session revision to PLC sync. Sync on and off live in
/// <see cref="PlcSyncSwitch"/>, the reconnect comparison in <see cref="PlcReconnectComparison"/>, the answers to its
/// offers in <see cref="PlcComparisonAnswers"/>, and the write pause they end in <see cref="IPlcSyncService"/>.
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

		_session.RecipeChanged += OnSessionRecipeChanged;
		_connection.StateChanged += OnConnectionStateChanged;
	}

	public bool IsSyncEnabled => _syncService.IsSyncEnabled;
	public bool IsConnected => _connection.IsConnected;
	public bool IsRecipeActive => _executionStream.IsRecipeActive;
	public IObservable<PlcExecutionInfo> ExecutionState => _executionStream.ExecutionState;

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

	/// <summary>
	/// Raised on the comparison thread with the PLC recipe a reconnect comparison offers to an empty screen. The
	/// subscriber takes it on the UI thread through <see cref="ApplyRecipeFromPlc"/>.
	/// </summary>
	public event Action<Recipe>? ReconnectRecipeAvailable
	{
		add => _reconnectTake.RecipeAvailable += value;
		remove => _reconnectTake.RecipeAvailable -= value;
	}

	private bool IsDisposed => Volatile.Read(ref _disposed) == 1;

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) == 1)
		{
			return;
		}

		_connection.StateChanged -= OnConnectionStateChanged;
		_session.RecipeChanged -= OnSessionRecipeChanged;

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

	/// <summary>Ends the reconnect take offer the UI could not take; sync turns off with this cause.</summary>
	public void AbandonReconnectRecipe(Recipe recipe, IError cause)
	{
		_answers.AbandonReconnectTake(recipe, cause);
	}

	/// <summary>
	/// Compares again once the app flow a conflict waited for has ended, against the current screen recipe. A conflict
	/// a link drop or sync off made stale starts nothing.
	/// </summary>
	public void CompareAgain(long conflictComparisonId)
	{
		_comparison.StartAgain(conflictComparisonId);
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

	/// <summary>Runs inside the session change, so a take ends the write pause only after sync saw its recipe.</summary>
	private void OnSessionRecipeChanged(RecipeRevision revision)
	{
		if (_syncService.IsSyncEnabled)
		{
			_syncService.NotifyRecipeChanged(revision.Recipe, revision.IsValid);
		}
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
