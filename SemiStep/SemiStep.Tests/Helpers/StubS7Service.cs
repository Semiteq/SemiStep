using System.Reactive.Subjects;

using FluentResults;

using SemiStep.Core.Plc;
using SemiStep.Core.Plc.Configuration;
using SemiStep.Core.Plc.S7.Protocol;
using SemiStep.Core.Plc.State;
using SemiStep.Core.Plc.Sync;
using SemiStep.Core.Recipes;

namespace SemiStep.Tests.Helpers;

public sealed class StubS7Service : IS7Connection, IS7Reader, IS7ExecutionStream, IDisposable
{
	private readonly Subject<PlcExecutionInfo> _executionState = new();
	private bool _disposed;

	public bool IsConnected { get; set; } = true;

	public DateTimeOffset? LastExchangeTime { get; set; }

	public bool IsRecipeActive { get; private set; }

	/// <summary>
	/// When true, <see cref="ConnectAsync"/> throws so that callers such as
	/// <c>PlcLifecycleManager.EnableSync</c> return a failed result.
	/// </summary>
	public bool ConnectShouldFail { get; set; }

	/// <summary>
	/// When true, <see cref="ConnectAsync"/> raises <c>Connected</c> before it returns, as the real
	/// <c>S7Service</c> does, so reconnect reconciliation starts before the <c>EnableSync</c> handshake ends.
	/// </summary>
	public bool RaiseConnectedDuringConnect { get; set; }

	public IObservable<PlcExecutionInfo> ExecutionState => _executionState;

	public void PushExecutionState(PlcExecutionInfo info)
	{
		IsRecipeActive = info.RecipeActive;
		_executionState.OnNext(info);
	}

	/// <summary>Faults the execution stream; the real monitor never does, yet a subscriber must survive it.</summary>
	public void FailExecutionState(Exception error)
	{
		_executionState.OnError(error);
	}

	public event Action<PlcConnectionState>? StateChanged;

	/// <summary>
	/// The managing area <see cref="ReadRecipeFromPlcAsync"/> reads first, as the real executor does: null fails the
	/// read, an uncommitted area returns <see cref="RecipeNotCommittedError"/>.
	/// </summary>
	public PlcManagingAreaState? ManagingAreaToReturn { get; set; }

	/// <summary>
	/// When set, <see cref="ReadRecipeFromPlcAsync"/> returns this recipe for a committed managing area.
	/// </summary>
	public Recipe? RecipeToReturn { get; set; }

	/// <summary>
	/// The result returned by <see cref="ReadProtocolVersionAsync"/>. Defaults to the matching
	/// protocol version so the <c>EnableSync</c> handshake succeeds; a mismatch test can override it.
	/// </summary>
	public Result<int> ProtocolVersionToReturn { get; set; } = Result.Ok(1);

	/// <summary>
	/// When true, <see cref="ReadProtocolVersionAsync"/> throws <see cref="TaskCanceledException"/>, as an S7.Net
	/// read timeout does, for the <c>EnableSync</c> rollback of a handshake that throws.
	/// </summary>
	public bool ProtocolVersionReadShouldThrowCanceled { get; set; }

	/// <summary>
	/// When set, the managing-area step of <see cref="ReadRecipeFromPlcAsync"/> awaits this gate (observing the
	/// token). Lets a test suspend reconnect reconciliation at the managing-area read and cancel
	/// the token mid-wait to prove the read is interrupted rather than polled.
	/// </summary>
	public ReadGate? ManagingAreaReadGate { get; set; }

	/// <summary>When true, the <see cref="ManagingAreaReadGate"/> wait ignores the token.</summary>
	public bool ManagingAreaReadIgnoresCancellation { get; set; }

	/// <summary>
	/// When set, <see cref="ReadProtocolVersionAsync"/> awaits this gate (observing the token) before
	/// returning. Lets a test suspend the <c>EnableSync</c> handshake at the version read and cancel
	/// the token mid-wait to exercise the genuine-cancel branch.
	/// </summary>
	public ReadGate? ProtocolVersionReadGate { get; set; }

	/// <summary>When set, <see cref="ConnectAsync"/> awaits this gate before it reports the connect.</summary>
	public ReadGate? ConnectGate { get; set; }

	/// <summary>When set, <see cref="ReadRecipeFromPlcAsync"/> throws it, as a failing comparison would.</summary>
	public Exception? ManagingAreaReadException { get; set; }

	/// <summary>Number of times <see cref="DeclareLinkLost"/> was called.</summary>
	public int DeclareLinkLostCallCount { get; private set; }

	/// <summary>
	/// When true (the default), <see cref="DeclareLinkLost"/> raises <see cref="StateChanged"/> with
	/// <see cref="PlcConnectionState.Disconnected"/>, as the real link-loss path does.
	/// </summary>
	public bool RaiseDisconnectedOnLinkLoss { get; set; } = true;

	/// <summary>Raises <see cref="StateChanged"/> with the given state.</summary>
	public void RaiseStateChanged(PlcConnectionState state)
	{
		StateChanged?.Invoke(state);
	}

	/// <summary>Number of times <see cref="ConnectAsync"/> was called.</summary>
	public int ConnectCallCount { get; private set; }

	public async Task ConnectAsync(PlcConnectionSettings settings)
	{
		ConnectCallCount++;

		if (ConnectGate is not null)
		{
			await ConnectGate.WaitAsync(CancellationToken.None);
		}

		if (ConnectShouldFail)
		{
			throw new InvalidOperationException("Stub PLC connection failure");
		}

		if (RaiseConnectedDuringConnect)
		{
			StateChanged?.Invoke(PlcConnectionState.Connected);
		}
	}

	public void DeclareLinkLost()
	{
		DeclareLinkLostCallCount++;

		if (RaiseDisconnectedOnLinkLoss)
		{
			StateChanged?.Invoke(PlcConnectionState.Disconnected);
		}
	}

	/// <summary>Number of times <see cref="DisconnectAsync"/> was called.</summary>
	public int DisconnectCallCount { get; private set; }

	public bool DisconnectShouldFail { get; set; }

	public Action? OnDisconnect { get; set; }

	public Task DisconnectAsync()
	{
		DisconnectCallCount++;
		OnDisconnect?.Invoke();

		return DisconnectShouldFail
			? throw new InvalidOperationException("Stub PLC disconnect failure")
			: Task.CompletedTask;
	}

	/// <summary>Number of managing-area reads, one per <see cref="ReadRecipeFromPlcAsync"/> call.</summary>
	public int ReadManagingAreaCallCount { get; private set; }

	/// <summary>Number of <see cref="ReadRecipeFromPlcAsync"/> calls that found a committed managing area.</summary>
	public int ReadRecipeFromPlcCallCount { get; private set; }

	private readonly TaskCompletionSource _recipeReadReached = new(TaskCreationOptions.RunContinuationsAsynchronously);

	/// <summary>Completes the first time <see cref="ReadRecipeFromPlcAsync"/> reaches the recipe data.</summary>
	public Task RecipeReadReached => _recipeReadReached.Task;

	public async Task<Result<Recipe>> ReadRecipeFromPlcAsync(CancellationToken ct = default)
	{
		ct.ThrowIfCancellationRequested();

		ReadManagingAreaCallCount++;

		if (ManagingAreaReadException is not null)
		{
			throw ManagingAreaReadException;
		}

		if (ManagingAreaReadGate is not null)
		{
			await ManagingAreaReadGate.WaitAsync(ManagingAreaReadIgnoresCancellation ? CancellationToken.None : ct);
		}

		if (ManagingAreaToReturn is null)
		{
			return Result.Fail<Recipe>(new NotConnectedError());
		}

		if (!ManagingAreaToReturn.Committed)
		{
			return Result.Fail<Recipe>(new RecipeNotCommittedError());
		}

		ReadRecipeFromPlcCallCount++;
		_recipeReadReached.TrySetResult();

		return RecipeToReturn is not null
			? Result.Ok(RecipeToReturn)
			: Result.Fail<Recipe>(new NotConnectedError());
	}

	/// <summary>Number of times <see cref="ReadProtocolVersionAsync"/> was called.</summary>
	public int ReadProtocolVersionCallCount { get; private set; }

	public Task<Result<int>> ReadProtocolVersionAsync(CancellationToken ct = default)
	{
		ct.ThrowIfCancellationRequested();

		ReadProtocolVersionCallCount++;

		return ProtocolVersionReadShouldThrowCanceled
			? throw new TaskCanceledException("Stub protocol version read timed out")
			: ProtocolVersionReadGate is not null
			? GateThenReadProtocolVersionAsync(ProtocolVersionReadGate, ct)
			: Task.FromResult(ProtocolVersionToReturn);
	}

	private async Task<Result<int>> GateThenReadProtocolVersionAsync(ReadGate gate, CancellationToken ct)
	{
		await gate.WaitAsync(ct);
		return ProtocolVersionToReturn;
	}

	public ValueTask DisposeAsync()
	{
		Dispose();
		return ValueTask.CompletedTask;
	}

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		_executionState.Dispose();
	}
}
