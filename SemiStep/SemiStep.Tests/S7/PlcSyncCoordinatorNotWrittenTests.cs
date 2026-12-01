using System.Reactive.Linq;

using AwesomeAssertions;

using SemiStep.Core.Plc.State;
using SemiStep.Core.Plc.Sync;
using SemiStep.Core.Recipes;
using SemiStep.Tests.Helpers;
using SemiStep.Tests.S7.Helpers;

using Xunit;

namespace SemiStep.Tests.S7;

/// <summary>The pause and the not-written cause each snapshot carries for the link slot.</summary>
[Trait("Component", "S7")]
[Trait("Area", "SyncCoordinator")]
[Trait("Category", "Unit")]
public sealed class PlcSyncCoordinatorNotWrittenTests
{
	private const int PrecheckRead = 1;
	private const int LastReadOfTransaction = 2;

	private static readonly TimeSpan _waitTimeout = TimeSpan.FromSeconds(5);

	private static CancellationToken TestToken => TestContext.Current.CancellationToken;

	[Fact]
	public void SyncOn_ReportsThePause_UntilTheComparisonEndsIt()
	{
		var (coordinator, _, _) = PlcSyncCoordinatorTests.Build(connected: true);

		coordinator.SetSyncEnabled(true);
		var whilePaused = Latest(coordinator).IsWritePaused;
		coordinator.EndWritePauseInSync();

		new[] { whilePaused, Latest(coordinator).IsWritePaused }.Should().Equal(true, false);
	}

	[Fact]
	public void KeepLocalWithWarnings_ReportsWarnings_AfterThePause()
	{
		var (coordinator, _, _) = PlcSyncCoordinatorTests.Build(connected: true);
		coordinator.SetSyncEnabled(true);

		coordinator.EndWritePause(Recipe.Empty, isValid: false);

		Latest(coordinator).Should().Match<PlcSessionSnapshot>(snapshot =>
			!snapshot.IsWritePaused && snapshot.NotWrittenCause == PlcNotWrittenCause.Warnings);
	}

	[Fact]
	public void FixedWarnings_ClearTheCause_WhileTheWriteWaitsForItsDebounce()
	{
		var (coordinator, _, _) = PlcSyncCoordinatorTests.Build(connected: true);
		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: false);
		var withWarnings = Latest(coordinator).NotWrittenCause;

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: true);

		new[] { withWarnings, Latest(coordinator).NotWrittenCause }
			.Should().Equal(PlcNotWrittenCause.Warnings, PlcNotWrittenCause.None);
	}

	[Fact]
	public async Task NormalWrite_InItsDebounceAndInFlight_HasNoCause()
	{
		var (coordinator, transport, _) = PlcSyncCoordinatorTests.Build(connected: true);
		var hold = new TransportHold(
			PlcSyncCoordinatorTests.BuildTestConfiguration().Layout.StringDb.DbNumber,
			LastReadOfTransaction,
			TaskCreationOptions.RunContinuationsAsynchronously);
		transport.BeforeRead = hold.OnCall;

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: true);
		var inDebounce = Latest(coordinator).NotWrittenCause;
		await hold.Reached.WaitAsync(_waitTimeout, TestToken);
		var inFlight = Latest(coordinator);
		hold.Release();

		new[] { inDebounce, inFlight.NotWrittenCause }.Should().Equal(PlcNotWrittenCause.None, PlcNotWrittenCause.None);
		inFlight.SyncStatus.Should().Be(PlcSyncStatus.Syncing);
	}

	[Fact]
	public async Task InvalidEdit_WhileAWriteIsInFlight_KeepsWarnings_AfterTheWrite()
	{
		var (coordinator, transport, _) = PlcSyncCoordinatorTests.Build(connected: true);
		var hold = HoldRead(transport, PlcSyncCoordinatorTests.BuildTestConfiguration().Layout.StringDb.DbNumber, LastReadOfTransaction);

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: true);
		await hold.Reached.WaitAsync(_waitTimeout, TestToken);
		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: false);
		hold.Release();
		await WaitForSyncedAsync(coordinator);

		Latest(coordinator).NotWrittenCause.Should().Be(PlcNotWrittenCause.Warnings);
	}

	[Fact]
	public async Task InvalidEdit_DuringThePrecheck_KeepsWarnings_AfterTheWrite()
	{
		var (coordinator, transport, _) = PlcSyncCoordinatorTests.Build(connected: true);
		var hold = HoldRead(transport, PlcSyncCoordinatorTests.BuildTestConfiguration().Layout.ExecutionDb.DbNumber, PrecheckRead);

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: true);
		await hold.Reached.WaitAsync(_waitTimeout, TestToken);
		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: false);
		hold.Release();
		await WaitForSyncedAsync(coordinator);

		Latest(coordinator).NotWrittenCause.Should().Be(PlcNotWrittenCause.Warnings);
	}

	[Fact]
	public async Task LinkLoss_DuringAWrite_ReportsThePause()
	{
		var (coordinator, transport, _) = PlcSyncCoordinatorTests.Build(connected: true);
		var hold = HoldRead(transport, PlcSyncCoordinatorTests.BuildTestConfiguration().Layout.StringDb.DbNumber, LastReadOfTransaction);

		coordinator.NotifyRecipeChanged(Recipe.Empty, isValid: true);
		await hold.Reached.WaitAsync(_waitTimeout, TestToken);
		coordinator.HandleConnectionLost();
		var afterTheLoss = Latest(coordinator);
		hold.Release();

		afterTheLoss.Should().Match<PlcSessionSnapshot>(snapshot =>
			snapshot.IsWritePaused && snapshot.SyncStatus == PlcSyncStatus.Failed);
	}

	internal static PlcSessionSnapshot Latest(PlcSyncCoordinator coordinator)
	{
		PlcSessionSnapshot? latest = null;
		using (coordinator.PlcState.Take(1).Subscribe(snapshot => latest = snapshot))
		{
		}

		return latest ?? throw new InvalidOperationException("PlcState replays its current snapshot");
	}

	private static TransportHold HoldRead(FakeS7Transport transport, int dbNumber, int heldCall)
	{
		var hold = new TransportHold(dbNumber, heldCall, TaskCreationOptions.RunContinuationsAsynchronously);
		transport.BeforeRead = hold.OnCall;

		return hold;
	}

	private static Task WaitForSyncedAsync(PlcSyncCoordinator coordinator)
	{
		return TestHelpers.WaitUntilAsync(
			() => coordinator.Snapshot.SyncStatus == PlcSyncStatus.Synced,
			_waitTimeout,
			TimeSpan.FromMilliseconds(20),
			TestToken);
	}
}
