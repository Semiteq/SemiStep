using System.Reactive.Linq;
using System.Reactive.Subjects;

using FluentResults;

using Microsoft.Extensions.Logging;

using SemiStep.Core.Plc.Configuration;
using SemiStep.Core.Plc.S7.Protocol;
using SemiStep.Core.Plc.Sync.Ownership;

namespace SemiStep.Core.Plc;

/// <summary>
/// Turns sync on and off one at a time behind one gate, the turn-offs the app posts included, and owns the sync
/// ownership lease and the version handshake of sync on.
/// </summary>
internal sealed class PlcSyncSwitch(
	IS7Connection connection,
	IS7Reader reader,
	IPlcSyncService syncService,
	IPlcSyncOwnership syncOwnership,
	PlcComparisonState state,
	ILogger logger,
	CancellationToken lifetime) : IDisposable
{
	private static readonly TimeSpan _disableWriteWaitTimeout = TimeSpan.FromSeconds(5);

	private readonly IS7Connection _connection = connection;
	private readonly IS7Reader _reader = reader;
	private readonly IPlcSyncService _syncService = syncService;
	private readonly IPlcSyncOwnership _syncOwnership = syncOwnership;
	private readonly PlcComparisonState _state = state;
	private readonly ILogger _logger = logger;
	private readonly CancellationToken _lifetime = lifetime;
	private readonly SemaphoreSlim _gate = new(1, 1);

	// Emitted under the comparison state lock, which serializes the posted turn-offs of several pool threads.
	private readonly Subject<IError> _turnOffs = new();

	// Written by Dispose (UI or teardown thread), read by the posted turn-offs on the thread pool; Interlocked.
	private int _disposed;
	private ISyncOwnershipLease? _ownershipLease;

	/// <summary>The reason of each turn-off the app makes by itself, emitted after the turn-off ends.</summary>
	public IObservable<IError> TurnOffs => _turnOffs.AsObservable();

	private bool IsDisposed => Volatile.Read(ref _disposed) == 1;

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) == 1)
		{
			return;
		}

		ReleaseOwnershipLease();
		lock (_state.Gate)
		{
			_turnOffs.OnCompleted();
			_turnOffs.Dispose();
		}
	}

	/// <summary>Returns whether the connect raised Connected, so the first comparison is due.</summary>
	public async Task<(Result Result, bool IsComparisonDue)> EnableAsync(PlcConfiguration config)
	{
		await _gate.WaitAsync();
		try
		{
			if (_syncService.IsSyncEnabled)
			{
				return (Result.Ok(), false);
			}

			var ownershipResult = _syncOwnership.TryAcquire(config.Connection);
			if (ownershipResult.IsFailed)
			{
				_logger.LogWarning(
					"PLC sync ownership refused: {Errors}",
					string.Join("; ", ownershipResult.Errors.Select(e => e.Message)));
				return (ownershipResult.ToResult(), false);
			}

			Volatile.Write(ref _ownershipLease, ownershipResult.Value);
			var result = await TurnOnAsync(config);
			var isComparisonDue = _state.EndEnabling();

			return (result, result.IsSuccess && isComparisonDue);
		}
		finally
		{
			_gate.Release();
		}
	}

	/// <summary>A call while sync is already off does nothing.</summary>
	public async Task DisableAsync()
	{
		await _gate.WaitAsync();
		try
		{
			if (_syncService.IsSyncEnabled)
			{
				await TurnOffAsync();
			}
		}
		finally
		{
			_gate.Release();
		}
	}

	/// <summary>
	/// Runs after the switch in progress, never inside the comparison or the reconnect loop, and is checked again
	/// when it runs (<see cref="PlcComparisonState.IsDue"/>).
	/// </summary>
	public void PostTurnOff(SyncTurnOff turnOff)
	{
		_ = Task.Run(() => RunTurnOffAsync(turnOff)).ContinueWith(
			task => _logger.LogError(task.Exception, "Turning PLC sync off failed"),
			CancellationToken.None,
			TaskContinuationOptions.OnlyOnFaulted,
			TaskScheduler.Default);
	}

	private async Task RunTurnOffAsync(SyncTurnOff turnOff)
	{
		await _gate.WaitAsync();
		try
		{
			if (IsDisposed || !_state.IsDue(turnOff))
			{
				_logger.LogInformation("PLC sync turn-off skipped: it is no longer due ({Reason})", turnOff.Reason.Message);
				return;
			}

			_logger.LogWarning("Turning PLC sync off: {Reason}", turnOff.Reason.Message);
			await TurnOffAsync();

			lock (_state.Gate)
			{
				if (!IsDisposed)
				{
					_turnOffs.OnNext(turnOff.Reason);
				}
			}
		}
		finally
		{
			_gate.Release();
		}
	}

	private async Task<Result> TurnOnAsync(PlcConfiguration config)
	{
		var result = await ConnectAndCheckVersionAsync(config);
		if (result.IsFailed)
		{
			_logger.LogWarning(
				"Enabling PLC sync failed: {Errors}",
				string.Join("; ", result.Errors.Select(error => error.Message)));
		}

		return result;
	}

	/// <summary>The version is read before a comparison may start, so a mismatched PLC is never compared or written.</summary>
	private async Task<Result> ConnectAndCheckVersionAsync(PlcConfiguration config)
	{
		_state.TurnOn(() => _syncService.SetSyncEnabled(true));
		try
		{
			await _connection.ConnectAsync(config.Connection);

			var versionResult = await ReadMatchingProtocolVersionAsync();
			if (versionResult.IsFailed)
			{
				RollBack();
				await _connection.DisconnectAsync();
			}

			return versionResult;
		}
		catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
		{
			RollBack();
			return Result.Fail(new SyncEnableCancelledError());
		}
		catch (Exception ex)
		{
			RollBack();
			return Result.Fail(new SyncEnableFailedError(ex.Message));
		}
	}

	private async Task<Result> ReadMatchingProtocolVersionAsync()
	{
		var versionResult = await _reader.ReadProtocolVersionAsync(_lifetime);
		return versionResult.IsFailed
			? versionResult.ToResult()
			: versionResult.Value != ProtocolConstants.ProtocolVersion
			? Result.Fail(new ProtocolVersionMismatchError(ProtocolConstants.ProtocolVersion, versionResult.Value))
			: Result.Ok();
	}

	private void RollBack()
	{
		_state.TurnOff(TurnSyncServiceOff);
		ReleaseOwnershipLease();
	}

	/// <summary>The lease is released last: until the write in flight and the session end, another instance must not write.</summary>
	private async Task TurnOffAsync()
	{
		_state.TurnOff(TurnSyncServiceOff);
		await WaitForWriteInFlightAsync();

		try
		{
			await _connection.DisconnectAsync();
		}
		catch (Exception ex)
		{
			_logger.LogWarning("Error while disconnecting from PLC: {Message}", ex.Message);
		}
		finally
		{
			ReleaseOwnershipLease();
		}
	}

	private void TurnSyncServiceOff()
	{
		_syncService.SetSyncEnabled(false);
		_syncService.ResetForDisable();
	}

	private async Task WaitForWriteInFlightAsync()
	{
		using var timeout = new CancellationTokenSource(_disableWriteWaitTimeout);
		try
		{
			await _syncService.WaitForPendingSyncAsync(timeout.Token);
		}
		catch (OperationCanceledException) when (timeout.IsCancellationRequested)
		{
			_logger.LogWarning(
				"Sync attempt did not finish within {Timeout}; disconnecting from PLC anyway",
				_disableWriteWaitTimeout);
		}
	}

	private void ReleaseOwnershipLease()
	{
		Interlocked.Exchange(ref _ownershipLease, null)?.Dispose();
	}
}
