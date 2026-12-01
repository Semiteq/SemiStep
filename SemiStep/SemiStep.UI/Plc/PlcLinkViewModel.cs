using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;

using ReactiveUI;

using SemiStep.Core.Plc.State;

using SemiStep.UI.Coordinator;

namespace SemiStep.UI.Plc;

/// <summary>
/// The status-bar link slot: one state over the PLC snapshots, the open conflict, the sync toggle, the read of a
/// PLC recipe take and the send at exit.
/// </summary>
public sealed class PlcLinkViewModel : ReactiveObject, IDisposable
{
	private readonly CompositeDisposable _disposables = [];
	private readonly ObservableAsPropertyHelper<PlcLinkView> _view;

	public PlcLinkViewModel(
		PlcUiAdapter plcUiAdapter,
		PlcLinkAddress address,
		IObservable<SyncToggleDirection> syncToggle,
		IObservable<bool> isTakeReading,
		IObservable<bool> isExitSending,
		IScheduler scheduler)
	{
		var latchedSnapshots = plcUiAdapter.PlcStateChanged
			.StartWith(plcUiAdapter.PlcSnapshot)
			.Scan(
				new LatchedSnapshot(PlcSessionSnapshot.InitialState, IsErrorLatched: false),
				(previous, snapshot) => new LatchedSnapshot(snapshot, Latch(previous.IsErrorLatched, snapshot.SyncStatus)));

		var conflictOpen = plcUiAdapter.PlcConflictOpenChanges
			.StartWith(plcUiAdapter.IsPlcConflictOpen)
			.DistinctUntilChanged();

		var toggleDirection = syncToggle
			.StartWith(SyncToggleDirection.None)
			.DistinctUntilChanged();

		// Both run inside an app flow, so they never hold together.
		var flowKind = isTakeReading
			.StartWith(false)
			.CombineLatest(
				isExitSending.StartWith(false),
				(isReading, isSending) => isSending ? PlcLinkKind.ExitSending
					: isReading ? PlcLinkKind.TakeReading
					: (PlcLinkKind?)null)
			.DistinctUntilChanged();

		var ageTicks = Observable.Interval(TimeSpan.FromSeconds(1), scheduler)
			.Select(_ => Unit.Default)
			.StartWith(Unit.Default);

		_view = latchedSnapshots
			.CombineLatest(
				conflictOpen,
				toggleDirection,
				flowKind,
				ageTicks,
				(latched, isConflictOpen, direction, kind, _) => (latched, isConflictOpen, direction, kind))
			.Select(input => PlcLinkView.Build(
				input.kind ?? Resolve(input.latched, input.isConflictOpen, input.direction),
				input.latched.Snapshot.NotWrittenCause,
				address,
				plcUiAdapter.LastExchangeTime,
				scheduler.Now))
			.ToProperty(this, x => x.View, initialValue: PlcLinkView.Build(
				PlcLinkKind.SyncOff, PlcNotWrittenCause.None, address, lastExchange: null, scheduler.Now))
			.DisposeWith(_disposables);
	}

	public PlcLinkView View => _view.Value;

	public void Dispose()
	{
		_disposables.Dispose();
	}

	private static bool Latch(bool isErrorLatched, PlcSyncStatus status)
	{
		return status switch
		{
			PlcSyncStatus.Failed => true,
			PlcSyncStatus.Synced or PlcSyncStatus.Idle => false,
			_ => isErrorLatched
		};
	}

	/// <summary>The first matching row wins; the order is the one in docs/readme.md, section 4.4.</summary>
	private static PlcLinkKind Resolve(LatchedSnapshot latched, bool isConflictOpen, SyncToggleDirection direction)
	{
		var snapshot = latched.Snapshot;
		var isLinkUp = snapshot.ConnectionState == PlcConnectionState.Connected;

		return direction switch
		{
			SyncToggleDirection.Disabling when snapshot.ConnectionState != PlcConnectionState.Disconnected
				=> PlcLinkKind.Disconnecting,
			_ when !snapshot.IsSyncEnabled => PlcLinkKind.SyncOff,
			SyncToggleDirection.Enabling when !isLinkUp => PlcLinkKind.Connecting,
			_ when !isLinkUp => PlcLinkKind.NoLink,
			_ when isConflictOpen => PlcLinkKind.Conflict,
			_ when snapshot.IsWritePaused => PlcLinkKind.Comparing,
			_ when latched.IsErrorLatched => PlcLinkKind.SyncError,
			_ when snapshot.NotWrittenCause != PlcNotWrittenCause.None => PlcLinkKind.NotWritten,
			_ => PlcLinkKind.Connected
		};
	}

	private sealed record LatchedSnapshot(PlcSessionSnapshot Snapshot, bool IsErrorLatched);
}
