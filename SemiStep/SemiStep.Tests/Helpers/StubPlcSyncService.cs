using System.Reactive.Subjects;

using FluentResults;

using SemiStep.Core.Plc;
using SemiStep.Core.Plc.State;
using SemiStep.Core.Recipes;

namespace SemiStep.Tests.Helpers;

public sealed class StubPlcSyncService : IPlcSyncService, IDisposable
{
	private readonly BehaviorSubject<PlcSessionSnapshot> _plcStateSubject = new(
		PlcSessionSnapshot.InitialState);
	private readonly Subject<IError> _faultsSubject = new();

	/// <summary>
	/// Reads the flag first and then runs <see cref="OnNextIsSyncEnabledRead"/>, so a test can turn sync off between
	/// a caller's check and its next step.
	/// </summary>
	public bool IsSyncEnabled
	{
		get
		{
			var isSyncEnabled = field;
			var hook = OnNextIsSyncEnabledRead;
			OnNextIsSyncEnabledRead = null;
			hook?.Invoke();

			return isSyncEnabled;
		}
		private set;
	}

	/// <summary>Runs once, inside the next read of <see cref="IsSyncEnabled"/>, and is then cleared.</summary>
	public Action? OnNextIsSyncEnabledRead { get; set; }

	public PlcSyncStatus Status { get; set; } = PlcSyncStatus.Idle;

	/// <summary>True by default, so a window a test closes with sync on closes without the exit send.</summary>
	public bool IsInSync { get; set; } = true;

	/// <summary>Answers <see cref="SendNowAsync"/>; the default succeeds at once.</summary>
	public Func<CancellationToken, Task<Result>> SendNow { get; set; } = _ => Task.FromResult(Result.Ok());

	/// <summary>Screen recipes passed to <see cref="SendNowAsync"/>, in order.</summary>
	public List<Recipe> SendNowCalls { get; } = [];

	/// <summary>The last snapshot pushed with <see cref="PushPlcState"/>.</summary>
	public PlcSessionSnapshot Snapshot => _plcStateSubject.Value;

	public IObservable<PlcSessionSnapshot> PlcState => _plcStateSubject;

	public IObservable<IError> Faults => _faultsSubject;

	/// <summary>True if <see cref="ResetForDisable"/> was called at least once.</summary>
	public bool WasResetForDisableCalled { get; private set; }

	/// <summary>True if <see cref="HandleConnectionLost"/> was called at least once.</summary>
	public bool WasHandleConnectionLostCalled { get; private set; }

	/// <summary>Number of times <see cref="NotifyRecipeChanged"/> was called.</summary>
	public int NotifyRecipeChangedCallCount { get; private set; }

	/// <summary>Calls recorded by <see cref="NotifyRecipeChanged"/>, in order.</summary>
	public List<(Recipe Recipe, bool IsValid)> NotifyRecipeChangedCalls { get; } = [];

	/// <summary>
	/// Runs once, at the end of the next <see cref="NotifyRecipeChanged"/> call, and is then cleared.
	/// Lets a test edit the session inside the push window the way the UI thread can. It must be
	/// one-shot: a session mutation re-enters <see cref="NotifyRecipeChanged"/> through
	/// <c>RecipeSession.Apply</c>.
	/// </summary>
	public Action? OnNextNotifyRecipeChanged { get; set; }

	public Task PendingSync { get; set; } = Task.CompletedTask;

	/// <summary>True from sync on or a link loss until a call ends the write pause.</summary>
	public bool IsWritePaused { get; private set; }

	/// <summary>
	/// Calls that ended the write pause, in order: the recipe passed and its validity for a pause that ends with a
	/// write, null for one that ends without a write.
	/// </summary>
	public List<(Recipe? Recipe, bool IsValid)> WritePauseEnds { get; } = [];

	/// <summary>Runs once, at the end of the next <see cref="EndWritePause"/> call, and is then cleared.</summary>
	public Action? OnNextWritePauseEnd { get; set; }

	/// <summary>Pushes a new PLC state snapshot to subscribers of <see cref="PlcState"/>.</summary>
	public void PushPlcState(PlcSessionSnapshot state)
	{
		_plcStateSubject.OnNext(state);
	}

	/// <summary>Pushes a fault to subscribers of <see cref="Faults"/>.</summary>
	public void PushFault(IError fault)
	{
		_faultsSubject.OnNext(fault);
	}

	public void NotifyRecipeChanged(Recipe recipe, bool isValid)
	{
		NotifyRecipeChangedCallCount++;
		NotifyRecipeChangedCalls.Add((recipe, isValid));

		var hook = OnNextNotifyRecipeChanged;
		OnNextNotifyRecipeChanged = null;
		hook?.Invoke();
	}

	public Task WaitForPendingSyncAsync(CancellationToken ct = default)
	{
		return PendingSync.WaitAsync(ct);
	}

	public void ResetForDisable()
	{
		WasResetForDisableCalled = true;
	}

	public void HandleConnectionLost()
	{
		WasHandleConnectionLostCalled = true;
		IsWritePaused = true;
	}

	public void EndWritePause(Recipe screenRecipe, bool isValid)
	{
		IsWritePaused = false;
		WritePauseEnds.Add((screenRecipe, isValid));

		var hook = OnNextWritePauseEnd;
		OnNextWritePauseEnd = null;
		hook?.Invoke();
	}

	public void EndWritePauseWithoutWrite()
	{
		IsWritePaused = false;
		WritePauseEnds.Add((null, false));
	}

	/// <summary>Sets <see cref="Status"/> to Synced and pushes a snapshot with it, as the real coordinator does.</summary>
	public void ConfirmInSync()
	{
		Status = PlcSyncStatus.Synced;
		_plcStateSubject.OnNext(_plcStateSubject.Value with
		{
			SyncStatus = PlcSyncStatus.Synced,
			IsWritePaused = IsWritePaused,
			NotWrittenCause = PlcNotWrittenCause.None
		});
	}

	public Task<Result> SendNowAsync(Recipe screenRecipe, CancellationToken ct)
	{
		SendNowCalls.Add(screenRecipe);
		return SendNow(ct);
	}

	public void SetSyncEnabled(bool value)
	{
		IsSyncEnabled = value;
		IsWritePaused = value;
	}

	public void UpdateConnectionState(PlcConnectionState state)
	{
	}

	public void Dispose()
	{
		_plcStateSubject.Dispose();
		_faultsSubject.Dispose();
	}
}
