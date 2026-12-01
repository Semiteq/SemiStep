using System.Collections.Concurrent;

using Avalonia.Headless.XUnit;
using Avalonia.Threading;

using AwesomeAssertions;

using FluentResults;

using SemiStep.Core.Plc.State;
using SemiStep.Core.Plc.Sync;
using SemiStep.Core.Recipes;
using SemiStep.Tests.Core.Helpers;
using SemiStep.Tests.Helpers;
using SemiStep.Tests.UI.Helpers;

using SemiStep.UI.Localization;
using SemiStep.UI.MainWindow;
using SemiStep.UI.MessageService;
using SemiStep.UI.Plc;

using Xunit;

namespace SemiStep.Tests.UI.MainWindow;

/// <summary>Raises real conflicts through the stub PLC, so every answer carries a live comparison ID.</summary>
[Trait("Component", "UI")]
[Trait("Area", "PlcConflict")]
[Trait("Category", "Integration")]
public sealed class MainWindowConflictResolutionTests : IAsyncLifetime
{
	private readonly UIFixture _fixture = new();
	private readonly ConcurrentQueue<IError> _turnOffReasons = new();
	private MainWindowViewModel _viewModel = null!;
	private IDisposable? _turnOffSubscription;

	public async ValueTask InitializeAsync()
	{
		await _fixture.InitializeAsync();
		_fixture.SeedRecipe(2);
		_viewModel = _fixture.CreateMainWindowViewModel();
		_turnOffSubscription = _fixture.Plc.SyncTurnOffs.Subscribe(_turnOffReasons.Enqueue);
	}

	public ValueTask DisposeAsync()
	{
		_turnOffSubscription?.Dispose();
		_viewModel.Dispose();
		return _fixture.DisposeAsync();
	}

	[AvaloniaFact]
	public async Task KeepLocal_EndsThePauseWithAWriteOfTheScreenRecipe()
	{
		_viewModel.ConflictFlow.ResolveConflictInteraction
			.RegisterHandler(context => context.SetOutput(PlcConflictChoice.KeepLocal));

		await RaiseConflictAsync();
		await WaitUntilAsync(() => _fixture.PlcSyncService.WritePauseEnds.Count > 0);

		_fixture.PlcSyncService.WritePauseEnds.Should().ContainSingle()
			.Which.Recipe.Should().BeSameAs(_fixture.Coordinator.CurrentRecipe);
		_fixture.PlcSyncService.IsWritePaused.Should().BeFalse();
		_fixture.PlcUiAdapter.IsSyncEnabled.Should().BeTrue();
	}

	[AvaloniaFact]
	public async Task LoadFromPlc_TakesThePlcRecipe_AndEndsThePauseWithoutAWrite()
	{
		_viewModel.ConflictFlow.ResolveConflictInteraction
			.RegisterHandler(context => context.SetOutput(PlcConflictChoice.LoadFromPlc));
		_fixture.Session.MarkSaved();

		var plcRecipe = await RaiseConflictAsync();
		await WaitUntilAsync(() => _fixture.PlcSyncService.WritePauseEnds.Count > 0);

		_fixture.PlcSyncService.WritePauseEnds.Should().ContainSingle()
			.Which.Recipe.Should().BeNull("the PLC already holds the recipe the screen now shows");
		_fixture.Coordinator.CurrentRecipe.StepCount.Should().Be(plcRecipe.StepCount);
		_fixture.PlcUiAdapter.IsSyncEnabled.Should().BeTrue();
	}

	[AvaloniaFact]
	public async Task LoadFromPlc_FailingTheCheck_TurnsSyncOff_AndKeepsTheScreenRecipe()
	{
		_viewModel.ConflictFlow.ResolveConflictInteraction
			.RegisterHandler(context => context.SetOutput(PlcConflictChoice.LoadFromPlc));
		_fixture.Session.MarkSaved();
		var recipeBefore = _fixture.Coordinator.CurrentRecipe;

		await RaiseConflictAsync(RecipeStubs.LoopsNestedDeeperThanLimit());
		await WaitForSyncOffAsync();

		_turnOffReasons.OfType<PlcRecipeNotLoadedError>().Should().ContainSingle();
		_fixture.Coordinator.CurrentRecipe.Should().BeSameAs(recipeBefore);
		_fixture.PlcSyncService.WritePauseEnds.Should().BeEmpty("nothing was written or replaced");
	}

	[AvaloniaFact]
	public async Task ClosedWithoutAChoice_TurnsSyncOff_AndReportsTheUnresolvedConflict()
	{
		_viewModel.ConflictFlow.ResolveConflictInteraction
			.RegisterHandler(context => context.SetOutput(PlcConflictChoice.Closed));
		var recipeBefore = _fixture.Coordinator.CurrentRecipe;

		await RaiseConflictAsync();
		await WaitForSyncOffAsync();

		_turnOffReasons.OfType<ConflictUnresolvedError>().Should().ContainSingle()
			.Which.DialogShowFailed.Should().BeFalse();
		_fixture.PlcSyncService.WritePauseEnds.Should().BeEmpty("nothing is written or replaced");
		_fixture.Coordinator.CurrentRecipe.Should().BeSameAs(recipeBefore);
		await WaitUntilAsync(() => _fixture.MessagePanel.Entries.Any(entry =>
			entry.Severity == MessageSeverity.Error
			&& entry.Message == ReasonLocalizer.Localize(new ConflictUnresolvedError(dialogShowFailed: false))));
	}

	[AvaloniaFact]
	public async Task ClosedWithoutAChoice_TurnsTheSwitchOff_WithNoEditAndNoToggle()
	{
		_viewModel.ConflictFlow.ResolveConflictInteraction
			.RegisterHandler(context => context.SetOutput(PlcConflictChoice.Closed));
		await RaiseConflictAsync();
		await WaitForSyncOffAsync();
		var raised = new List<string>();
		_viewModel.PropertyChanged += (_, args) => raised.Add(args.PropertyName ?? string.Empty);
		// The stub publishes no snapshot on a switch; PlcSyncCoordinator publishes this one on every switch.
		_fixture.PlcSyncService.PushPlcState(_fixture.PlcSyncService.Snapshot with { IsSyncEnabled = false });
		await WaitUntilAsync(() => raised.Contains(nameof(MainWindowViewModel.IsSyncEnabled)));

		_viewModel.IsSyncEnabled.Should().BeFalse();
	}

	[AvaloniaFact]
	public async Task SyncTurnedOffMessage_OutlivesEdits_UntilSyncTurnsOnAgain()
	{
		_viewModel.ConflictFlow.ResolveConflictInteraction
			.RegisterHandler(context => context.SetOutput(PlcConflictChoice.Closed));
		var message = ReasonLocalizer.Localize(new ConflictUnresolvedError(dialogShowFailed: false));
		await RaiseConflictAsync();
		await WaitForSyncOffAsync();
		await WaitUntilAsync(() => _fixture.MessagePanel.Entries.Any(entry => entry.Message == message));

		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId).IsSuccess.Should().BeTrue();
		_fixture.MessagePanel.ClearOperation();
		Dispatcher.UIThread.RunJobs();

		_fixture.MessagePanel.Entries.Should().Contain(entry => entry.Message == message,
			"an edit does not clear the reason sync turned off");

		(await _fixture.PlcUiAdapter.EnableSync()).IsSuccess.Should().BeTrue();
		_fixture.PlcSyncService.PushPlcState(
			new PlcSessionSnapshot(PlcConnectionState.Connecting, PlcSyncStatus.Idle, IsSyncEnabled: true));
		await WaitUntilAsync(() => _fixture.MessagePanel.Entries.All(entry => entry.Message != message));
	}

	[AvaloniaFact]
	public async Task DialogThatThrows_TurnsSyncOff_AndReportsTheShowFailure()
	{
		_viewModel.ConflictFlow.ResolveConflictInteraction.RegisterHandler(
			_ => throw new InvalidOperationException("dialog boom"));

		await RaiseConflictAsync();
		await WaitForSyncOffAsync();

		_turnOffReasons.OfType<ConflictUnresolvedError>().Should().ContainSingle()
			.Which.DialogShowFailed.Should().BeTrue();
		_fixture.PlcSyncService.WritePauseEnds.Should().BeEmpty();
		await WaitUntilAsync(() => _fixture.MessagePanel.Entries.Any(entry =>
			entry.Severity == MessageSeverity.Error && entry.Message.Contains(Resources.PlcConflictDialogShowFailed)));
	}

	[AvaloniaFact]
	public async Task NoHandlerRegistered_TurnsSyncOff_AsADialogThatCannotBeShown()
	{
		await RaiseConflictAsync();
		await WaitForSyncOffAsync();

		_turnOffReasons.OfType<ConflictUnresolvedError>().Should().ContainSingle()
			.Which.DialogShowFailed.Should().BeTrue();
	}

	[AvaloniaFact]
	public async Task KeepLocal_ClickedAfterALinkDrop_WritesNothing()
	{
		var answer = new TaskCompletionSource<PlcConflictChoice>();
		_viewModel.ConflictFlow.ResolveConflictInteraction.RegisterHandler(async context =>
			context.SetOutput(await answer.Task));

		await RaiseConflictAsync();
		_fixture.S7Service.RaiseStateChanged(PlcConnectionState.Disconnected);
		answer.SetResult(PlcConflictChoice.KeepLocal);
		Dispatcher.UIThread.RunJobs();

		_fixture.PlcSyncService.WritePauseEnds.Should().BeEmpty("the answer belongs to a comparison the drop made stale");
		_fixture.PlcSyncService.IsWritePaused.Should().BeTrue();
		_fixture.PlcUiAdapter.IsSyncEnabled.Should().BeTrue();
	}

	[AvaloniaFact]
	public async Task OpenConflict_ShowsConflictInTheLinkSlot_OverComparing_UntilAnswered()
	{
		var answer = new TaskCompletionSource<PlcConflictChoice>();
		_viewModel.ConflictFlow.ResolveConflictInteraction.RegisterHandler(async context =>
			context.SetOutput(await answer.Task));

		await RaiseConflictAsync();
		PushLink(isWritePaused: true);
		var whileOpen = _viewModel.PlcLink.View;
		answer.SetResult(PlcConflictChoice.KeepLocal);
		await WaitUntilAsync(() => _fixture.PlcSyncService.WritePauseEnds.Count > 0);
		PushLink(isWritePaused: false);

		whileOpen.Kind.Should().Be(PlcLinkKind.Conflict);
		whileOpen.IsRedDot.Should().BeTrue();
		whileOpen.ToolTip.Should().Contain(Resources.LinkConflictHint);
		_viewModel.PlcLink.View.Kind.Should().Be(PlcLinkKind.Connected);
	}

	[AvaloniaFact]
	public async Task OpenConflict_GivesWayToNoLink()
	{
		var answer = new TaskCompletionSource<PlcConflictChoice>();
		_viewModel.ConflictFlow.ResolveConflictInteraction.RegisterHandler(async context =>
			context.SetOutput(await answer.Task));

		await RaiseConflictAsync();
		PushLink(isWritePaused: true, PlcConnectionState.Disconnected);

		_viewModel.PlcLink.View.Kind.Should().Be(PlcLinkKind.NoLink);
		answer.SetResult(PlcConflictChoice.KeepLocal);
	}

	/// <summary>
	/// The stub sync service emits no snapshots, so a test pushes the one the real coordinator would.
	/// </summary>
	private void PushLink(bool isWritePaused, PlcConnectionState connection = PlcConnectionState.Connected)
	{
		_fixture.PlcSyncService.PushPlcState(new PlcSessionSnapshot(
			connection,
			PlcSyncStatus.Idle,
			IsSyncEnabled: true,
			IsWritePaused: isWritePaused));
		Dispatcher.UIThread.RunJobs();
	}

	/// <summary>Turns sync on over a local recipe and raises a reconnect whose PLC recipe differs.</summary>
	private async Task<Recipe> RaiseConflictAsync(Recipe? plcRecipe = null)
	{
		var conflictingRecipe = plcRecipe ?? RecipeStubs.WithSteps(RecipeTestDriver.WaitActionId, 1);
		_fixture.S7Service.ManagingAreaToReturn =
			new PlcManagingAreaState(Committed: true, RecipeLines: conflictingRecipe.StepCount);
		_fixture.S7Service.RecipeToReturn = conflictingRecipe;
		(await _fixture.PlcUiAdapter.EnableSync()).IsSuccess.Should().BeTrue();

		var conflictRaised = false;
		_fixture.Plc.PlcRecipeConflictDetected += _ => conflictRaised = true;
		_fixture.S7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await WaitUntilAsync(() => conflictRaised);
		Dispatcher.UIThread.RunJobs();

		return conflictingRecipe;
	}

	private Task WaitForSyncOffAsync()
	{
		return WaitUntilAsync(() => !_fixture.PlcUiAdapter.IsSyncEnabled && !_turnOffReasons.IsEmpty);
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
