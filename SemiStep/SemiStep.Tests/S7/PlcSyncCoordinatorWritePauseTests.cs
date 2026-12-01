using AwesomeAssertions;

using SemiStep.Core.Plc.State;
using SemiStep.Core.Recipes;
using SemiStep.Tests.Helpers;
using SemiStep.Tests.S7.Helpers;

using Xunit;

namespace SemiStep.Tests.S7;

[Trait("Component", "S7")]
[Trait("Area", "WritePause")]
[Trait("Category", "Unit")]
public sealed class PlcSyncCoordinatorWritePauseTests
{
	private const int LastReadOfTransaction = 2;

	private static readonly TimeSpan _waitTimeout = TimeSpan.FromSeconds(5);
	private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(20);

	private static CancellationToken TestToken => TestContext.Current.CancellationToken;

	[Fact]
	public async Task SyncOn_HoldsANotifiedRecipe_UntilThePauseEndsWithAWrite()
	{
		var (coordinator, transport, _) = PlcSyncCoordinatorTests.Build(connected: true);
		coordinator.SetSyncEnabled(true);

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: true);
		await coordinator.WaitForPendingSyncAsync(TestToken);
		transport.WriteLog.Should().BeEmpty("sync on starts a write pause");

		coordinator.EndWritePause(Recipe.Empty, isValid: true);

		await WaitForAsync(() => transport.WriteLog.Count > 0
			&& coordinator.Snapshot.SyncStatus == PlcSyncStatus.Synced);
		transport.WriteLog.Should().NotBeEmpty();
	}

	[Fact]
	public async Task EndWritePause_WithNothingNotified_WritesTheScreenRecipe()
	{
		var (coordinator, transport, _) = PlcSyncCoordinatorTests.Build(connected: true);
		coordinator.SetSyncEnabled(true);

		coordinator.EndWritePause(Recipe.Empty, isValid: true);

		await WaitForAsync(() => transport.WriteLog.Count > 0
			&& coordinator.Snapshot.SyncStatus == PlcSyncStatus.Synced);
		transport.WriteLog.Should().NotBeEmpty();
	}

	[Fact]
	public async Task LinkLoss_DropsTheDebouncedWrite_AndHoldsEditsAfterIt()
	{
		var (coordinator, transport, _) = PlcSyncCoordinatorTests.Build(connected: true);

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: true);
		coordinator.HandleConnectionLost();
		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: true);
		await coordinator.WaitForPendingSyncAsync(TestToken);

		transport.WriteLog.Should().BeEmpty("the link loss starts a write pause");
	}

	[Fact]
	public async Task WriteInFlightAtLinkLoss_EndsWithItsTokenCancelled_AndStartsNoOtherWrite()
	{
		var (coordinator, transport, _) = PlcSyncCoordinatorTests.Build(connected: true);
		var hold = new TransportHold(
			PlcSyncCoordinatorTests.BuildTestConfiguration().Layout.StringDb.DbNumber,
			LastReadOfTransaction,
			TaskCreationOptions.RunContinuationsAsynchronously);
		transport.BeforeRead = hold.OnCall;

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: true);
		await hold.Reached.WaitAsync(_waitTimeout, TestToken);
		var transactionWrites = transport.WriteLog.Count;
		coordinator.HandleConnectionLost();
		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: true);

		hold.HeldToken.IsCancellationRequested.Should().BeTrue("the link loss cancels the token of the write in flight");
		hold.Release();
		await coordinator.WaitForPendingSyncAsync(TestToken);
		await coordinator.WaitForPendingSyncAsync(TestToken);

		transport.WriteLog.Should().HaveCount(transactionWrites, "the edit made during the pause waits for its end");
	}

	[Fact]
	public async Task EndWritePause_WithARecipeThatHasWarnings_WritesNothing()
	{
		var (coordinator, transport, _) = PlcSyncCoordinatorTests.Build(connected: true);
		coordinator.SetSyncEnabled(true);

		coordinator.EndWritePause(Recipe.Empty, isValid: false);
		await coordinator.WaitForPendingSyncAsync(TestToken);

		transport.WriteLog.Should().BeEmpty();
		coordinator.Snapshot.SyncStatus.Should().Be(PlcSyncStatus.OutOfSync);
	}

	[Fact]
	public async Task EndWritePauseInSync_DropsTheHeldRecipe_AndLetsTheNextEditWrite()
	{
		var (coordinator, transport, _) = PlcSyncCoordinatorTests.Build(connected: true);
		coordinator.SetSyncEnabled(true);
		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: true);

		coordinator.EndWritePauseInSync();
		await coordinator.WaitForPendingSyncAsync(TestToken);
		transport.WriteLog.Should().BeEmpty("the PLC already holds the screen recipe");

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: true);
		await WaitForAsync(() => transport.WriteLog.Count > 0
			&& coordinator.Snapshot.SyncStatus == PlcSyncStatus.Synced);
		transport.WriteLog.Should().NotBeEmpty("the pause has ended");
	}

	[Fact]
	public async Task EndWritePauseInSync_AfterAFailedWrite_SetsTheStatusToSynced()
	{
		var (coordinator, transport, _) = PlcSyncCoordinatorTests.Build(connected: true);
		transport.WriteException = new InvalidOperationException("transport write blew up");
		var layout = PlcSyncCoordinatorTests.BuildTestConfiguration().Layout;
		transport.SetReadResponseForDb(layout.IntDb.DbNumber, (_, count) => new byte[count]);
		transport.SetReadResponseForDb(layout.FloatDb.DbNumber, (_, count) => new byte[count]);
		transport.SetReadResponseForDb(layout.StringDb.DbNumber, (_, count) => new byte[count]);
		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: true);
		await WaitForAsync(() => coordinator.Snapshot.SyncStatus == PlcSyncStatus.Failed);
		var snapshots = new List<PlcSessionSnapshot>();
		using var subscription = coordinator.PlcState.Subscribe(snapshots.Add);

		coordinator.EndWritePauseInSync();

		coordinator.Snapshot.SyncStatus.Should().Be(PlcSyncStatus.Synced);
		snapshots.Last().SyncStatus.Should().Be(PlcSyncStatus.Synced, "the link slot clears its error latch on it");
	}

	[Fact]
	public void EndWritePauseInSync_AfterATakeWithWarnings_EndsWithASnapshotThatHoldsNothingUnwritten()
	{
		var (coordinator, _, _) = PlcSyncCoordinatorTests.Build(connected: true);
		var snapshots = new List<PlcSessionSnapshot>();
		using var subscription = coordinator.PlcState.Subscribe(snapshots.Add);
		coordinator.HandleConnectionLost();
		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: false);

		coordinator.EndWritePauseInSync();

		snapshots.Last().Should().Match<PlcSessionSnapshot>(snapshot =>
			snapshot.SyncStatus == PlcSyncStatus.Synced
			&& !snapshot.IsWritePaused
			&& snapshot.NotWrittenCause == PlcNotWrittenCause.None);
	}

	[Fact]
	public async Task EditAfterSyncOff_StartsNoWrite()
	{
		var (coordinator, transport, _) = PlcSyncCoordinatorTests.Build(connected: true);
		coordinator.SetSyncEnabled(true);
		coordinator.EndWritePauseInSync();
		coordinator.SetSyncEnabled(false);

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: true);
		await coordinator.WaitForPendingSyncAsync(TestToken);

		transport.WriteLog.Should().BeEmpty("an edit that read the flag before an app turn-off must not write after it");
	}

	private static Task WaitForAsync(Func<bool> predicate)
	{
		return TestHelpers.WaitUntilAsync(predicate, _waitTimeout, _pollInterval, TestToken);
	}
}
