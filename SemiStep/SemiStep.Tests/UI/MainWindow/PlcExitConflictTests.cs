using Avalonia.Headless.XUnit;
using Avalonia.Threading;

using AwesomeAssertions;

using SemiStep.Core.Plc.State;
using SemiStep.Tests.Core.Helpers;
using SemiStep.Tests.Helpers;
using SemiStep.Tests.UI.Helpers;

using SemiStep.UI.MainWindow;
using SemiStep.UI.Plc;
using SemiStep.UI.ShutdownService;

using Xunit;

using MainWindowView = SemiStep.UI.MainWindow.MainWindow;

namespace SemiStep.Tests.UI.MainWindow;

/// <summary>A PLC conflict meets the exit flow: it names the reason, and a conflict that starts during exit waits.</summary>
[Trait("Component", "UI")]
[Trait("Area", "ExitFlow")]
[Trait("Category", "Integration")]
public sealed class PlcExitConflictTests : IAsyncLifetime
{
	private const int PlcStepCount = 3;

	private readonly UIFixture _fixture = new();
	private readonly List<PlcExitDialogViewModel> _exitDialogs = [];
	private MainWindowViewModel _viewModel = null!;
	private MainWindowView _window = null!;
	private int _conflictsRaised;
	private int _conflictDialogCount;

	public async ValueTask InitializeAsync()
	{
		await _fixture.InitializeAsync();
		_fixture.SeedRecipe(2);
		_fixture.Session.MarkSaved();
		_viewModel = _fixture.CreateMainWindowViewModel();
		_fixture.Plc.PlcRecipeConflictDetected += _ => Interlocked.Increment(ref _conflictsRaised);
		_viewModel.RecipeGrid.Initialize();
		_window = new MainWindowView { ViewModel = _viewModel };
		_window.Show();
		Dispatcher.UIThread.RunJobs();
		_viewModel.ConflictFlow.ResolveConflictInteraction.RegisterHandler(context =>
		{
			_conflictDialogCount++;
			context.SetOutput(PlcConflictChoice.KeepLocal);
		});
		(await _fixture.PlcUiAdapter.EnableSync()).IsSuccess.Should().BeTrue();
		_fixture.PlcSyncService.IsInSync = false;
	}

	public async ValueTask DisposeAsync()
	{
		foreach (var dialog in _window.OwnedWindows.ToList())
		{
			dialog.Close();
		}

		Dispatcher.UIThread.RunJobs();
		_fixture.PlcSyncService.IsInSync = true;
		_fixture.Session.MarkSaved();
		_window.Close();
		_viewModel.Dispose();
		await _fixture.DisposeAsync();
	}

	[AvaloniaTheory]
	[InlineData(PlcConnectionState.Connected, PlcExitReason.Conflict)]
	[InlineData(PlcConnectionState.Disconnected, PlcExitReason.NoLink)]
	public async Task WaitingConflict_IsTheReason_UnlessTheLinkIsDown(
		PlcConnectionState shownLink,
		PlcExitReason expected)
	{
		AnswerExitDialog(PlcExitChoice.Cancel);
		var outerFlow = _viewModel.AppFlows.Begin();
		await RaiseConflictAsync();
		_fixture.PlcUiAdapter.IsPlcConflictOpen.Should().BeTrue();
		_fixture.PlcSyncService.PushPlcState(Paused(shownLink));

		var mayClose = await _viewModel.PlcExit.MayCloseAsync();

		mayClose.Should().BeFalse();
		var dialog = _exitDialogs.Should().ContainSingle().Subject;
		dialog.Reason.Should().Be(expected);
		dialog.IsIncompleteWarningVisible.Should().BeFalse();
		_fixture.PlcSyncService.SendNowCalls.Should().BeEmpty();
		outerFlow.Dispose();
		await WaitUntilAsync(() => _conflictDialogCount == 1);
	}

	[AvaloniaFact]
	public async Task ConflictDuringTheExitDialog_Waits_AndComparesAgainWhenTheExitIsCancelled()
	{
		_fixture.PlcSyncService.PushPlcState(Paused(PlcConnectionState.Connected));
		var readsBeforeConflict = -1;
		_viewModel.PlcExit.ConfirmCloseInteraction.RegisterHandler(async context =>
		{
			readsBeforeConflict = _fixture.S7Service.ReadManagingAreaCallCount;
			await RaiseConflictAsync();
			Dispatcher.UIThread.RunJobs();
			_conflictDialogCount.Should().Be(0, "the conflict waits for the exit flow");
			context.SetOutput(PlcExitChoice.Cancel);
		});

		_window.Close();
		await WaitUntilAsync(() => readsBeforeConflict >= 0 && _viewModel.AppFlows.IsIdle && _conflictDialogCount == 1);

		_conflictsRaised.Should().Be(2, "the comparison runs again once the exit is cancelled");
		_fixture.S7Service.ReadManagingAreaCallCount.Should().BeGreaterThan(readsBeforeConflict + 1);
		_window.IsVisible.Should().BeTrue();
	}

	[AvaloniaFact]
	public async Task ConflictDuringTheExitDialog_EndsWithTheWindow_WhenTheOperatorClosesWithoutWrite()
	{
		_fixture.PlcSyncService.PushPlcState(Paused(PlcConnectionState.Connected));
		var readsAfterConflict = -1;
		_viewModel.PlcExit.ConfirmCloseInteraction.RegisterHandler(async context =>
		{
			await RaiseConflictAsync();
			Dispatcher.UIThread.RunJobs();
			_conflictDialogCount.Should().Be(0, "the conflict waits for the exit flow");
			readsAfterConflict = _fixture.S7Service.ReadManagingAreaCallCount;
			context.SetOutput(PlcExitChoice.CloseWithoutWrite);
		});

		_window.Close();
		await WaitUntilAsync(() => !_window.IsVisible);
		await SettleAsync();

		_conflictDialogCount.Should().Be(0);
		_conflictsRaised.Should().Be(1);
		_fixture.S7Service.ReadManagingAreaCallCount.Should().Be(readsAfterConflict, "no comparison runs after close");
	}

	private static PlcSessionSnapshot Paused(PlcConnectionState connection)
	{
		return new PlcSessionSnapshot(connection, PlcSyncStatus.Synced, IsSyncEnabled: true, IsWritePaused: true);
	}

	private void AnswerExitDialog(PlcExitChoice choice)
	{
		_viewModel.PlcExit.ConfirmCloseInteraction.RegisterHandler(context =>
		{
			_exitDialogs.Add(context.Input);
			context.SetOutput(choice);
		});
	}

	/// <summary>A reconnect whose PLC recipe differs from the screen recipe.</summary>
	private async Task RaiseConflictAsync()
	{
		var raisedBefore = _conflictsRaised;
		var plcRecipe = RecipeStubs.WithSteps(RecipeTestDriver.WaitActionId, PlcStepCount);
		_fixture.S7Service.ManagingAreaToReturn = new PlcManagingAreaState(Committed: true, RecipeLines: PlcStepCount);
		_fixture.S7Service.RecipeToReturn = plcRecipe;
		_fixture.S7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await WaitUntilAsync(() => _conflictsRaised > raisedBefore);
	}

	private static async Task SettleAsync()
	{
		for (var i = 0; i < 10; i++)
		{
			Dispatcher.UIThread.RunJobs();
			await Task.Delay(10, TestContext.Current.CancellationToken);
		}
	}

	private static async Task WaitUntilAsync(Func<bool> predicate)
	{
		await TestHelpers.WaitUntilAsync(
			() =>
			{
				Dispatcher.UIThread.RunJobs();
				return predicate();
			},
			TestContext.Current.CancellationToken);
	}
}
