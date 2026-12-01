using FluentResults;

using Microsoft.Extensions.Logging;

using SemiStep.Core.Plc.Configuration;
using SemiStep.Core.Plc.State;
using SemiStep.Core.Plc.Sync;
using SemiStep.Core.Recipes;

namespace SemiStep.Core.Plc.S7;

internal sealed class S7Service : IS7Connection, IS7Reader, IS7ExecutionStream
{
	private static readonly TimeSpan _reconnectInitialDelay = TimeSpan.FromSeconds(1);
	private static readonly TimeSpan _reconnectMaxDelay = TimeSpan.FromSeconds(30);

	private readonly IS7Driver _s7Driver;
	private readonly PlcExecutionMonitor _plcExecutionMonitor;
	private readonly PlcTransactionExecutor _plcTransactionExecutor;
	private readonly PlcConfiguration _plcConfiguration;
	private readonly ILogger<S7Service> _logger;
	private readonly Lock _stateLock = new();
	private readonly ConnectionStateChangeQueue _stateChanges;

	// The container calls DisposeAsync once per registration that resolved this instance.
	private int _disposeStarted;

	// Every field below is guarded by _stateLock: the UI connect/disconnect path writes them, and the
	// keep-alive, poll and reconnect loops (thread pool) read and write them.
	private PlcConnectionState _state = PlcConnectionState.Disconnected;
	private bool _autoReconnectEnabled;
	private PlcConnectionSettings? _settings;
	private CancellationTokenSource? _reconnectCts;
	private Task? _reconnectTask;
	private CancellationTokenSource? _keepAliveCts;
	private Task? _keepAliveTask;

	public S7Service(
		IS7Driver s7Driver,
		PlcExecutionMonitor plcExecutionMonitor,
		PlcTransactionExecutor plcTransactionExecutor,
		PlcConfiguration plcConfiguration,
		ILogger<S7Service> logger)
	{
		_s7Driver = s7Driver;
		_plcExecutionMonitor = plcExecutionMonitor;
		_plcTransactionExecutor = plcTransactionExecutor;
		_plcConfiguration = plcConfiguration;
		_logger = logger;
		_stateChanges = new ConnectionStateChangeQueue(logger);
		_s7Driver.RequestDeadlinePassed += OnRequestDeadlinePassed;
	}

	/// <summary>A set can return before subscribers see the new state, while another thread delivers an earlier one.</summary>
	public PlcConnectionState State
	{
		get
		{
			lock (_stateLock)
			{
				return _state;
			}
		}
		private set
		{
			lock (_stateLock)
			{
				if (_state == value)
				{
					return;
				}
				_state = value;
				_stateChanges.Enqueue(value, StateChanged);
			}
			_stateChanges.Deliver();
		}
	}

	public async ValueTask DisposeAsync()
	{
		if (Interlocked.Exchange(ref _disposeStarted, 1) == 1)
		{
			return;
		}

		_s7Driver.RequestDeadlinePassed -= OnRequestDeadlinePassed;
		await DisconnectAsync();
		_plcExecutionMonitor.Dispose();
	}

	public bool IsConnected => State == PlcConnectionState.Connected;

	public bool IsRecipeActive => _plcExecutionMonitor.LastKnown.RecipeActive;

	public IObservable<PlcExecutionInfo> ExecutionState => _plcExecutionMonitor.State;

	public DateTimeOffset? LastExchangeTime => _plcTransactionExecutor.LastExchangeTime;

	public event Action<PlcConnectionState>? StateChanged;

	public async Task ConnectAsync(PlcConnectionSettings settings)
	{
		lock (_stateLock)
		{
			_settings = settings;
			_autoReconnectEnabled = true;
		}

		await ConnectInternalAsync();
	}

	public async Task DisconnectAsync()
	{
		Task? reconnectTaskToAwait;
		lock (_stateLock)
		{
			_autoReconnectEnabled = false;
			reconnectTaskToAwait = StopReconnectLoop();
		}

		if (reconnectTaskToAwait is not null)
		{
			try
			{
				await reconnectTaskToAwait;
			}
			catch (OperationCanceledException)
			{
			}
		}

		var keepAliveTaskToAwait = StopKeepAlive();
		if (keepAliveTaskToAwait is not null)
		{
			try
			{
				await keepAliveTaskToAwait;
			}
			catch (OperationCanceledException)
			{
			}
		}

		await _plcExecutionMonitor.StopAsync();

		if (_s7Driver.IsConnected)
		{
			await _s7Driver.DisconnectAsync();
		}

		State = PlcConnectionState.Disconnected;
		_logger.LogInformation("Disconnected from PLC");
	}

	public async Task<Result<PlcManagingAreaState>> ReadManagingAreaAsync(CancellationToken ct = default)
	{
		var result = await _plcTransactionExecutor.ReadManagingAreaAsync(ct);
		if (result.IsFailed)
		{
			_logger.LogWarning("Failed to read managing area from PLC: {Reason}", result.Errors.Count > 0 ? result.Errors[0].Message : "(no message)");
			return result.ToResult<PlcManagingAreaState>();
		}
		return result;
	}

	public async Task<Result<Recipe>> ReadRecipeFromPlcAsync(CancellationToken ct = default)
	{
		var result = await _plcTransactionExecutor.ReadRecipeFromPlcAsync(ct);
		if (result.IsFailed)
		{
			_logger.LogWarning("Failed to read recipe from PLC: {Reason}", result.Errors.Count > 0 ? result.Errors[0].Message : "(no message)");
		}
		return result;
	}

	public async Task<Result<int>> ReadProtocolVersionAsync(CancellationToken ct = default)
	{
		var result = await _plcTransactionExecutor.ReadProtocolVersionAsync(ct);
		if (result.IsFailed)
		{
			_logger.LogWarning("Failed to read protocol version from PLC: {Reason}", result.Errors.Count > 0 ? result.Errors[0].Message : "(no message)");
		}
		return result;
	}

	internal void OnConnectionLost()
	{
		if (TryMarkLinkLost())
		{
			CompleteLinkLoss();
		}
	}

	private bool TryMarkLinkLost()
	{
		lock (_stateLock)
		{
			if (_state != PlcConnectionState.Connected)
			{
				return false;
			}

			_state = PlcConnectionState.Disconnected;
			_stateChanges.Enqueue(PlcConnectionState.Disconnected, StateChanged);
			return true;
		}
	}

	private void CompleteLinkLoss()
	{
		_stateChanges.Deliver();

		_ = StopKeepAlive();
		_plcExecutionMonitor.Stop();
		_logger.LogWarning("PLC connection lost");

		StartReconnectLoop();
	}

	public void DeclareLinkLost()
	{
		// The caller can be a StateChanged subscriber, and OnConnectionLost raises StateChanged synchronously.
		_ = Task.Run(CloseAndDeclareLinkLostAsync).ContinueWith(
			task => _logger.LogError(task.Exception, "Declaring PLC link loss after a failed read failed"),
			CancellationToken.None,
			TaskContinuationOptions.OnlyOnFaulted,
			TaskScheduler.Default);
	}

	/// <summary>The reconnect loop starts only after the close, so the close cannot hit a new link.</summary>
	private async Task CloseAndDeclareLinkLostAsync()
	{
		if (!TryMarkLinkLost())
		{
			return;
		}

		try
		{
			await _s7Driver.DisconnectAsync();
		}
		finally
		{
			CompleteLinkLoss();
		}
	}

	private void OnRequestDeadlinePassed()
	{
		// The timed-out request can be the execution poll, and OnConnectionLost waits for that poll to stop.
		_ = Task.Run(OnConnectionLost).ContinueWith(
			task => _logger.LogError(task.Exception, "Declaring PLC link loss after a passed transport deadline failed"),
			CancellationToken.None,
			TaskContinuationOptions.OnlyOnFaulted,
			TaskScheduler.Default);
	}

	private async Task ConnectInternalAsync()
	{
		PlcConnectionSettings? settings;
		lock (_stateLock)
		{
			settings = _settings;
		}

		if (settings is null)
		{
			throw new InvalidOperationException("Connection settings not configured");
		}

		State = PlcConnectionState.Connecting;
		_logger.LogInformation("Connecting to PLC at {IpAddress}...", settings.IpAddress);

		try
		{
			await _s7Driver.ConnectAsync(settings);
			State = PlcConnectionState.Connected;
			_logger.LogInformation("Connected to PLC at {IpAddress}", settings.IpAddress);

			_plcExecutionMonitor.Start();
			StartKeepAlive();
		}
		catch (Exception ex)
		{
			State = PlcConnectionState.Disconnected;
			_logger.LogError(ex, "Failed to connect to PLC at {IpAddress}", settings.IpAddress);

			throw;
		}
	}

	private void StartKeepAlive()
	{
		lock (_stateLock)
		{
			// A loss between the Connected flip and this call has already run StopKeepAlive.
			if (_keepAliveTask is not null || _state != PlcConnectionState.Connected)
			{
				return;
			}

			var keepAliveCts = new CancellationTokenSource();
			// Taken now: a stop can dispose the source before the loop starts, and .Token would then throw.
			var token = keepAliveCts.Token;
			_keepAliveCts = keepAliveCts;
			_keepAliveTask = Task.Run(() => KeepAliveLoopAsync(token), CancellationToken.None);
		}
	}

	private Task? StopKeepAlive()
	{
		lock (_stateLock)
		{
			_keepAliveCts?.Cancel();
			_keepAliveCts?.Dispose();
			_keepAliveCts = null;

			var taskToAwait = _keepAliveTask;
			_keepAliveTask = null;

			return taskToAwait;
		}
	}

	private async Task KeepAliveLoopAsync(CancellationToken ct)
	{
		var intervalMs = _plcConfiguration.ProtocolSettings.KeepAliveIntervalMs;

		while (!ct.IsCancellationRequested)
		{
			try
			{
				await Task.Delay(intervalMs, ct);
				await _plcTransactionExecutor.KeepAliveReadAsync(ct);
			}
			catch (OperationCanceledException)
			{
				return;
			}
			catch (Exception ex)
			{
				_logger.LogWarning("Keep-alive probe failed, connection assumed lost: {Message}", ex.Message);
				OnConnectionLost();

				return;
			}
		}
	}

	private void StartReconnectLoop()
	{
		lock (_stateLock)
		{
			if (!_autoReconnectEnabled || _state != PlcConnectionState.Disconnected || _reconnectTask is not null)
			{
				return;
			}

			var reconnectCts = new CancellationTokenSource();
			// Taken now: a stop can dispose the source before the loop starts, and .Token would then throw.
			var token = reconnectCts.Token;
			_reconnectCts = reconnectCts;
			_reconnectTask = Task.Run(() => ReconnectLoopAsync(reconnectCts, token), CancellationToken.None);
		}
	}

	private Task? StopReconnectLoop()
	{
		lock (_stateLock)
		{
			_reconnectCts?.Cancel();
			_reconnectCts?.Dispose();
			_reconnectCts = null;

			var taskToAwait = _reconnectTask;
			_reconnectTask = null;

			return taskToAwait;
		}
	}

	private async Task ReconnectLoopAsync(CancellationTokenSource reconnectCts, CancellationToken ct)
	{
		try
		{
			await RetryConnectAsync(ct);
		}
		finally
		{
			ReleaseReconnectLoop(reconnectCts);
		}
	}

	private void ReleaseReconnectLoop(CancellationTokenSource reconnectCts)
	{
		lock (_stateLock)
		{
			if (_reconnectCts != reconnectCts)
			{
				return;
			}

			_reconnectCts = null;
			_reconnectTask = null;

			// A loss between the Connected flip and this release found this loop still registered.
			StartReconnectLoop();
		}

		reconnectCts.Dispose();
	}

	private async Task RetryConnectAsync(CancellationToken ct)
	{
		var delay = _reconnectInitialDelay;

		while (!ct.IsCancellationRequested)
		{
			try
			{
				await Task.Delay(delay, ct);
				await ConnectInternalAsync();

				return;
			}
			catch (OperationCanceledException) when (ct.IsCancellationRequested)
			{
				return;
			}
			catch (Exception ex)
			{
				_logger.LogWarning("Reconnection attempt failed, retrying in {Delay}s: {Message}", delay.TotalSeconds, ex.Message);
				delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, _reconnectMaxDelay.TotalSeconds));
			}
		}
	}
}
