using System.Collections.Concurrent;
using System.Reactive.Linq;

using AwesomeAssertions;

using FluentResults;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using SemiStep.Core.Configuration;
using SemiStep.Core.Plc.Configuration;
using SemiStep.Core.Plc.Configuration.Memory;
using SemiStep.Core.Plc.S7.Serialization;
using SemiStep.Core.Plc.State;
using SemiStep.Core.Plc.Sync;
using SemiStep.Core.Recipes;
using SemiStep.Tests.Helpers;
using SemiStep.Tests.S7.Helpers;

using Xunit;

namespace SemiStep.Tests.S7;

[Trait("Component", "S7")]
[Trait("Area", "SyncCoordinator")]
[Trait("Category", "Unit")]
public sealed class PlcSyncCoordinatorTests
{
	internal static PlcConfiguration BuildTestConfiguration()
	{
		var layout = new PlcProtocolLayout(
			ManagingDb: ManagingDbLayout.Default,
			IntDb: new DataDbLayout(DbNumber: 3, CapacityOffset: 0, CurrentSizeOffset: 4, DataStartOffset: 8),
			FloatDb: new DataDbLayout(DbNumber: 4, CapacityOffset: 0, CurrentSizeOffset: 4, DataStartOffset: 8),
			StringDb: new DataDbLayout(DbNumber: 5, CapacityOffset: 0, CurrentSizeOffset: 4, DataStartOffset: 8),
			ExecutionDb: ExecutionDbLayout.Default);

		return new PlcConfiguration(
			PlcConnectionSettings.Default,
			PlcProtocolSettings.Default,
			layout);
	}

	internal static (
		PlcSyncCoordinator Coordinator,
		FakeS7Transport Transport,
		StubS7ServiceForSync ConnectionService) Build(bool connected = false, ILoggerFactory? loggerFactory = null)
	{
		var transport = new FakeS7Transport();
		transport.SetConnected(connected);

		var connectionService = new StubS7ServiceForSync(connected);
		var converter = new RecipeConverter(BuildMinimalRecipeMetadataRegistry());
		var configuration = BuildTestConfiguration();
		var arrayCodec = TestArrayCodecFactory.Create(configuration);
		var executor = new PlcTransactionExecutor(
			transport, converter, arrayCodec, configuration, NullLogger<PlcTransactionExecutor>.Instance);
		var coordinator = new PlcSyncCoordinator(
			executor, connectionService, connectionService, loggerFactory ?? NullLoggerFactory.Instance);

		// Sync on with the comparison already decided, so an edit writes as in a running session.
		coordinator.SetSyncEnabled(true);
		coordinator.EndWritePauseInSync();

		return (coordinator, transport, connectionService);
	}

	private static RecipeMetadataRegistry BuildMinimalRecipeMetadataRegistry()
	{
		var config = new AppConfiguration(
			Properties: TestRecipeMetadataRegistryFactory.DefaultStringProperty(),
			Columns: new Dictionary<string, GridColumnDefinition>(),
			Groups: new Dictionary<string, GroupDefinition>(),
			Actions: new Dictionary<int, ActionDefinition>(),
			GridStyle: GridStyleOptions.Default,
			PlcConfiguration: PlcConfiguration.Default,
			Ui: new AppUiOptions("ru"));

		return new RecipeMetadataRegistry(config);
	}

	[Fact]
	public void NotifyRecipeChanged_IsValidFalse_SetsStatusOutOfSync()
	{
		var (coordinator, _, _) = Build();

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: false);

		coordinator.Snapshot.SyncStatus.Should().Be(PlcSyncStatus.OutOfSync);
	}

	[Fact]
	public void NotifyRecipeChanged_IsValidFalse_DoesNotScheduleWrite()
	{
		var (coordinator, transport, _) = Build(connected: false);

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: false);

		transport.WriteLog.Should().BeEmpty(
			"an invalid recipe must never trigger a write to the PLC");
	}

	[Fact]
	public void SetSyncEnabled_EachSwitch_EmitsASnapshotWithTheNewFlag()
	{
		var (coordinator, _, _) = Build();
		var flags = new List<bool>();
		using var sub = coordinator.PlcState.Skip(1).Select(s => s.IsSyncEnabled).Subscribe(flags.Add);

		coordinator.SetSyncEnabled(true);
		coordinator.SetSyncEnabled(false);

		flags.Should().Equal(true, false);
	}

	[Fact]
	public void NotifyRecipeChanged_IsValidFalse_EmitsOutOfSyncSnapshot()
	{
		var (coordinator, _, _) = Build();
		PlcSessionSnapshot? received = null;
		using var sub = coordinator.PlcState.Skip(1).Take(1).Subscribe(s => received = s);

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: false);

		received.Should().NotBeNull();
		received!.SyncStatus.Should().Be(PlcSyncStatus.OutOfSync);
	}

	[Fact]
	public void NotifyRecipeChanged_IsValidFalse_StatusChangedMultipleTimes_OnlyEmitsWhenValueChanges()
	{
		var (coordinator, _, _) = Build();
		var snapshots = new List<PlcSessionSnapshot>();

		// Skip the initial state emitted on subscription.
		using var sub = coordinator.PlcState.Skip(1).Subscribe(snapshots.Add);

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: false);
		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: false);

		snapshots.Should().HaveCount(1,
			"PlcState must not emit a new snapshot when the status value has not changed");
	}

	[Fact]
	public void NotifyRecipeChanged_IsValidTrue_StatusStaysUnchanged_WhenNotConnected()
	{
		var (coordinator, transport, _) = Build(connected: false);

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: true);

		coordinator.Snapshot.SyncStatus.Should().Be(PlcSyncStatus.Synced,
			"debounce is queued but sync does not execute when disconnected");
		transport.WriteLog.Should().BeEmpty();
	}

	[Fact]
	public async Task FirstWriteFromIdle_GoesThroughSyncing_ToSyncedAndConfirmed()
	{
		var (coordinator, transport, _) = Build(connected: true);
		coordinator.SetSyncEnabled(false);
		coordinator.ResetForDisable();
		coordinator.SetSyncEnabled(true);
		var statuses = new ConcurrentQueue<PlcSyncStatus>();
		using var subscription = coordinator.PlcState
			.Select(snapshot => snapshot.SyncStatus)
			.DistinctUntilChanged()
			.Subscribe(statuses.Enqueue);

		coordinator.EndWritePause(Recipe.Empty, isValid: true);
		await TestHelpers.WaitUntilAsync(
			() => coordinator.Snapshot.SyncStatus == PlcSyncStatus.Synced,
			timeout: TimeSpan.FromSeconds(5),
			pollInterval: TimeSpan.FromMilliseconds(20),
			cancellationToken: TestContext.Current.CancellationToken);

		statuses.Should().Equal(PlcSyncStatus.Idle, PlcSyncStatus.Syncing, PlcSyncStatus.Synced);
		transport.WriteLog.Should().NotBeEmpty();
		coordinator.IsInSync.Should().BeTrue();
	}

	[Fact]
	public async Task NotifyRecipeChanged_IsValidTrue_Connected_ExecutesSyncAfterDebounce()
	{
		var (coordinator, transport, connectionService) = Build(connected: true);
		connectionService.SetConnected(true);

		var layout = BuildTestConfiguration().Layout;
		transport.SetReadResponseForDb(layout.IntDb.DbNumber, (_, count) => new byte[count]);
		transport.SetReadResponseForDb(layout.FloatDb.DbNumber, (_, count) => new byte[count]);
		transport.SetReadResponseForDb(layout.StringDb.DbNumber, (_, count) => new byte[count]);

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: true);

		// Wait for the SUT-internal 1000 ms debounce to elapse and the resulting sync to complete.
		await coordinator.WaitForPendingSyncAsync(TestContext.Current.CancellationToken);

		// (a) Observable state: WaitForPendingSyncAsync returns when the pending sync is scheduled to complete,
		// but PlcState propagation through the Rx pipeline is not strictly synchronous,
		// so poll the observable side effect.
		await TestHelpers.WaitUntilAsync(
			() => transport.WriteLog.Count > 0,
			timeout: TimeSpan.FromMilliseconds(2500),
			pollInterval: TimeSpan.FromMilliseconds(20),
			cancellationToken: TestContext.Current.CancellationToken);

		transport.WriteLog.Should().NotBeEmpty(
			"after debounce period, a valid recipe should have been written to the PLC");
	}

	[Fact]
	public async Task NotifyRecipeChanged_IsValidTrue_Connected_EventuallySetsStatusSynced()
	{
		var (coordinator, transport, connectionService) = Build(connected: true);

		var layout = BuildTestConfiguration().Layout;
		transport.SetReadResponseForDb(layout.IntDb.DbNumber, (_, count) => new byte[count]);
		transport.SetReadResponseForDb(layout.FloatDb.DbNumber, (_, count) => new byte[count]);
		transport.SetReadResponseForDb(layout.StringDb.DbNumber, (_, count) => new byte[count]);

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: true);

		await coordinator.WaitForPendingSyncAsync(TestContext.Current.CancellationToken);

		// (a) Observable state: poll the snapshot status until the sync pipeline transitions to Synced.
		await TestHelpers.WaitUntilAsync(
			() => transport.WriteLog.Count > 0 && coordinator.Snapshot.SyncStatus == PlcSyncStatus.Synced,
			timeout: TimeSpan.FromMilliseconds(2500),
			pollInterval: TimeSpan.FromMilliseconds(20),
			cancellationToken: TestContext.Current.CancellationToken);

		coordinator.Snapshot.SyncStatus.Should().Be(PlcSyncStatus.Synced);
	}

	[Fact]
	public async Task Dispose_PreventsSubsequentNotifications()
	{
		var (coordinator, _, _) = Build(connected: false);
		await coordinator.DisposeAsync();

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: false);

		coordinator.Snapshot.SyncStatus.Should().Be(PlcSyncStatus.Synced,
			"after disposal, notifications must be ignored");
	}

	[Fact]
	public void HandleConnectionLost_EmitsExactlyOneFault()
	{
		var (coordinator, _, _) = Build(connected: false);
		coordinator.SetSyncEnabled(true);

		var faults = new List<IError>();
		using var subscription = coordinator.Faults.Subscribe(faults.Add);

		coordinator.HandleConnectionLost();

		faults.Should().ContainSingle(
			"a runtime connection loss must emit exactly one fault on the Faults channel");
		faults[0].Should().BeOfType<ConnectionLostError>();
		faults[0].Message.ToLowerInvariant().Should().Contain("connection");
	}

	[Fact]
	public void HandleConnectionLost_DoesNotEmitFailureOnStateStream()
	{
		var (coordinator, _, _) = Build(connected: false);
		coordinator.SetSyncEnabled(true);

		var snapshotsAfterSubscription = new List<PlcSessionSnapshot>();
		using var subscription = coordinator.PlcState
			.Skip(1)
			.Subscribe(snapshotsAfterSubscription.Add);

		coordinator.HandleConnectionLost();

		snapshotsAfterSubscription.Should().BeEmpty(
			"connection loss must not push a new snapshot on PlcState; the fault travels on the Faults channel");
	}

	[Fact]
	public void ReconnectAfterConnectionLost_EmitsNoFurtherFault()
	{
		var (coordinator, _, _) = Build(connected: false);
		coordinator.SetSyncEnabled(true);

		var faults = new List<IError>();
		using var subscription = coordinator.Faults.Subscribe(faults.Add);

		coordinator.HandleConnectionLost();
		faults.Should().ContainSingle("the connection loss emits one fault");

		// One-shot faults do not linger: reconnecting must not re-emit the connection-lost fault.
		coordinator.UpdateConnectionState(PlcConnectionState.Connected);

		faults.Should().ContainSingle(
			"a reconnect must not re-emit the one-shot connection-lost fault");
	}

	[Fact]
	public void ReEnableAfterConnectionLostThenCleanDisable_EmitsNoFurtherFault()
	{
		var (coordinator, _, _) = Build(connected: false);

		var faults = new List<IError>();
		using var subscription = coordinator.Faults.Subscribe(faults.Add);

		coordinator.SetSyncEnabled(true);
		coordinator.HandleConnectionLost();
		faults.Should().ContainSingle("the connection loss emits one fault");

		// A clean disable followed by a re-enable must not republish the (one-shot) fault.
		coordinator.SetSyncEnabled(false);
		coordinator.ResetForDisable();
		coordinator.SetSyncEnabled(true);

		faults.Should().ContainSingle(
			"re-enabling sync after a clean disable must not republish the connection-lost fault");
	}

	[Fact]
	public async Task NotifyRecipeChanged_IsValidTrue_Disconnected_DebounceAbortLeavesStatusUnchanged()
	{
		var (coordinator, transport, _) = Build(connected: false);
		var faults = new List<IError>();
		using var subscription = coordinator.Faults.Subscribe(faults.Add);

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: true);

		// The debounce elapses, but CheckCanSyncAsync aborts the sync because the PLC is not connected.
		await coordinator.WaitForPendingSyncAsync(TestContext.Current.CancellationToken);

		coordinator.Snapshot.SyncStatus.Should().Be(PlcSyncStatus.Synced,
			"a debounce that fires while disconnected must abort cleanly without transitioning to Failed");
		transport.WriteLog.Should().BeEmpty(
			"no write may reach the PLC while disconnected");
		faults.Should().BeEmpty(
			"the !IsConnected debounce-abort must stay silent; HandleConnectionLost already owns the connection-lost fault");
	}

	[Fact]
	public async Task SyncWriteFailure_EmitsTypedFaultCarryingException()
	{
		var (coordinator, transport, _) = Build(connected: true);
		const string FailureMessage = "transport write blew up";
		transport.WriteException = new InvalidOperationException(FailureMessage);

		var layout = BuildTestConfiguration().Layout;
		transport.SetReadResponseForDb(layout.IntDb.DbNumber, (_, count) => new byte[count]);
		transport.SetReadResponseForDb(layout.FloatDb.DbNumber, (_, count) => new byte[count]);
		transport.SetReadResponseForDb(layout.StringDb.DbNumber, (_, count) => new byte[count]);

		var faults = new List<IError>();
		using var subscription = coordinator.Faults.Subscribe(faults.Add);

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: true);
		await coordinator.WaitForPendingSyncAsync(TestContext.Current.CancellationToken);

		await TestHelpers.WaitUntilAsync(
			() => faults.Count > 0,
			timeout: TimeSpan.FromMilliseconds(2500),
			pollInterval: TimeSpan.FromMilliseconds(20),
			cancellationToken: TestContext.Current.CancellationToken);

		faults.Should().ContainSingle("a sync-write failure must emit exactly one fault");
		faults[0].Should().BeOfType<PlcCommandFailedError>(
			"the fault must carry the typed envelope so the panel localizes it by type");
		faults[0].Reasons.OfType<ExceptionalError>()
			.Should().ContainSingle("CausedBy must retain the underlying exception in the result chain")
			.Which.Exception.Message.Should().Be(FailureMessage,
				"the original exception rides CausedBy for the diagnostics log");
		coordinator.Snapshot.SyncStatus.Should().Be(PlcSyncStatus.Failed);
	}

	[Fact]
	public async Task SyncWhenRecipeActiveOnPlc_EmitsTypedRecipeActiveFault()
	{
		var (coordinator, transport, _) = Build(connected: true);

		var layout = BuildTestConfiguration().Layout;

		// Drive IsRecipeActiveAsync true: the execution-state DB read reports the recipe as active.
		transport.SetReadResponseForDb(layout.ExecutionDb.DbNumber, (_, count) =>
		{
			var bytes = new byte[count];
			bytes[layout.ExecutionDb.RecipeActiveOffset] = 1;
			return bytes;
		});

		var faults = new List<IError>();
		using var subscription = coordinator.Faults.Subscribe(faults.Add);

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: true);
		await coordinator.WaitForPendingSyncAsync(TestContext.Current.CancellationToken);

		await TestHelpers.WaitUntilAsync(
			() => faults.Count > 0,
			timeout: TimeSpan.FromMilliseconds(2500),
			pollInterval: TimeSpan.FromMilliseconds(20),
			cancellationToken: TestContext.Current.CancellationToken);

		faults.Should().ContainSingle("a sync blocked by an active recipe must emit exactly one fault");
		faults[0].Should().BeOfType<RecipeActiveError>(
			"the fault must carry the typed error so the panel localizes it by type");
		transport.WriteLog.Should().BeEmpty(
			"no write may reach the PLC while a recipe is active");
		coordinator.Snapshot.SyncStatus.Should().NotBe(PlcSyncStatus.Failed,
			"an active recipe defers the sync, it is not a sync error");
	}
}
