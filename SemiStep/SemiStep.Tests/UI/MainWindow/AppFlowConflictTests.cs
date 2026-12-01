using System.Collections.Concurrent;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;

using Avalonia.Headless.XUnit;
using Avalonia.Threading;

using AwesomeAssertions;

using FluentResults;

using SemiStep.Core.Plc.State;
using SemiStep.Core.Recipes;
using SemiStep.Tests.Core.Helpers;
using SemiStep.Tests.Helpers;
using SemiStep.Tests.UI.Helpers;

using SemiStep.UI.MainWindow;
using SemiStep.UI.Plc;
using SemiStep.UI.RecipeFile;

using Xunit;

using MainWindowView = SemiStep.UI.MainWindow.MainWindow;

namespace SemiStep.Tests.UI.MainWindow;

/// <summary>A conflict meets an app flow: it waits, it never stacks, and a link drop closes the dialog.</summary>
[Trait("Component", "UI")]
[Trait("Area", "AppFlow")]
[Trait("Category", "Integration")]
public sealed class AppFlowConflictTests : IAsyncLifetime
{
	private const int PlcStepCount = 3;
	private const int FileStepCount = 4;

	private readonly UIFixture _fixture = new();
	private readonly ConcurrentQueue<IError> _turnOffReasons = new();
	private readonly List<int> _dialogLocalStepCounts = [];
	private readonly string _filePath = Path.Combine(Path.GetTempPath(), $"app-flow-{Guid.NewGuid():N}.csv");
	private MainWindowViewModel _viewModel = null!;
	private MainWindowView? _window;
	private IDisposable? _turnOffSubscription;
	private int _conflictsRaised;
	private int _conflictDialogCount;

	public async ValueTask InitializeAsync()
	{
		await _fixture.InitializeAsync();
		_fixture.SeedRecipe(2);
		_viewModel = _fixture.CreateMainWindowViewModel();
		_turnOffSubscription = _fixture.Plc.SyncTurnOffs.Subscribe(_turnOffReasons.Enqueue);
		_fixture.Plc.PlcRecipeConflictDetected += _ => Interlocked.Increment(ref _conflictsRaised);
	}

	public async ValueTask DisposeAsync()
	{
		if (_window is not null)
		{
			foreach (var dialog in _window.OwnedWindows.ToList())
			{
				dialog.Close();
			}

			Dispatcher.UIThread.RunJobs();
			_fixture.Session.MarkSaved();
			_window.Close();
		}

		_turnOffSubscription?.Dispose();
		_viewModel.Dispose();
		await _fixture.DisposeAsync();
		File.Delete(_filePath);
	}

	[AvaloniaFact]
	public async Task LinkDropWhileTheDialogIsOpen_ClosesIt_KeepsSyncOnAndThePause_AndComparesOnTheNextConnect()
	{
		ShowWindow();
		await RaiseConflictAsync();
		await WaitUntilAsync(() => ConflictDialogs().Count == 1);

		_fixture.S7Service.RaiseStateChanged(PlcConnectionState.Disconnected);
		await WaitUntilAsync(() => ConflictDialogs().Count == 0 && _fixture.AppFlows.IsIdle);

		_fixture.PlcUiAdapter.IsSyncEnabled.Should().BeTrue("a link drop is not the operator closing the dialog");
		_turnOffReasons.Should().BeEmpty();
		_fixture.PlcSyncService.IsWritePaused.Should().BeTrue();
		_fixture.PlcSyncService.WritePauseEnds.Should().BeEmpty();

		_fixture.S7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await WaitUntilAsync(() => ConflictDialogs().Count == 1);

		_fixture.S7Service.ReadRecipeFromPlcCallCount.Should().Be(2, "the next connect compares again");
	}

	[AvaloniaFact]
	public async Task SecondConflictWhileTheDialogIsOpen_NeverStacksASecondDialog()
	{
		ShowWindow();
		await RaiseConflictAsync();
		await WaitUntilAsync(() => ConflictDialogs().Count == 1);
		var maxDialogs = 0;

		_fixture.S7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await WaitUntilAsync(() =>
		{
			maxDialogs = Math.Max(maxDialogs, ConflictDialogs().Count);
			return _conflictsRaised >= 2;
		});
		for (var i = 0; i < 20; i++)
		{
			Dispatcher.UIThread.RunJobs();
			maxDialogs = Math.Max(maxDialogs, ConflictDialogs().Count);
			await Task.Delay(10, TestContext.Current.CancellationToken);
		}

		maxDialogs.Should().Be(1);
		ConflictDialogs().Should().ContainSingle();
	}

	[AvaloniaFact]
	public async Task LinkDropAndReconnectWhileTheSaveAsPickerIsOpen_SavesThenAbandonsTheTake_AndShowsOneDialogAfter()
	{
		var picker = new TaskCompletionSource<string?>();
		var pickerEntered = new TaskCompletionSource();
		AnswerPrompt(UnsavedChangesChoice.Save);
		_viewModel.RecipeFile.SaveFileInteraction.RegisterHandler(async context =>
		{
			pickerEntered.TrySetResult();
			context.SetOutput(await picker.Task);
		});
		AnswerConflict(PlcConflictChoice.LoadFromPlc, PlcConflictChoice.KeepLocal);
		var screenStepCount = _fixture.Coordinator.CurrentRecipe.StepCount;

		await RaiseConflictAsync();
		await WaitUntilAsync(() => pickerEntered.Task.IsCompleted);
		_fixture.S7Service.RaiseStateChanged(PlcConnectionState.Disconnected);
		_fixture.S7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await WaitUntilAsync(() => _conflictsRaised == 2);
		await SettleAsync();

		_conflictDialogCount.Should().Be(1, "the new conflict waits behind the picker");

		picker.SetResult(_filePath);
		await WaitUntilAsync(() => _conflictDialogCount == 2);
		await WaitUntilAsync(() => _fixture.PlcSyncService.WritePauseEnds.Count > 0);

		(await _fixture.CsvService.LoadAsync(_filePath)).Value.StepCount.Should().Be(screenStepCount);
		_fixture.Coordinator.CurrentRecipe.StepCount.Should().Be(screenStepCount, "the stale take is abandoned");
		_viewModel.RecipeFile.IsTakenFromPlc.Should().BeFalse();
	}

	[AvaloniaFact]
	public async Task LinkDropWhileTheSaveAsPickerIsOpen_SavesThenAbandonsTheTake_WithoutTheDialogAgain()
	{
		AnswerPrompt(UnsavedChangesChoice.Save);
		_viewModel.RecipeFile.SaveFileInteraction.RegisterHandler(context =>
		{
			_fixture.S7Service.RaiseStateChanged(PlcConnectionState.Disconnected);
			context.SetOutput(_filePath);
		});
		AnswerConflict(PlcConflictChoice.LoadFromPlc, PlcConflictChoice.KeepLocal);
		var screenRecipe = _fixture.Coordinator.CurrentRecipe;

		await RaiseConflictAsync();
		await WaitUntilAsync(() => File.Exists(_filePath));
		await SettleAsync();

		_conflictDialogCount.Should().Be(1);
		_fixture.Coordinator.CurrentRecipe.Should().BeSameAs(screenRecipe);
		_fixture.PlcSyncService.WritePauseEnds.Should().BeEmpty();
		_fixture.PlcUiAdapter.IsSyncEnabled.Should().BeTrue();
		_viewModel.IsBusy.Should().BeFalse();
	}

	[AvaloniaFact]
	public async Task ConflictBehindTheOpenPicker_ShowsTheFileUnwritten_ThenComparesAgainstIt()
	{
		await WriteRecipeFileAsync(FileStepCount);
		_fixture.Session.MarkSaved();
		var picker = new TaskCompletionSource<string?>();
		_viewModel.RecipeFile.OpenFileInteraction
			.RegisterHandler(async context => context.SetOutput(await picker.Task));
		AnswerConflict(PlcConflictChoice.KeepLocal);
		var open = _viewModel.RecipeFile.LoadRecipeCommand.Execute().ToTask();

		await RaiseConflictAsync();
		await SettleAsync();
		PushLink(isWritePaused: true);

		_conflictDialogCount.Should().Be(0, "the conflict waits for the Open flow");
		_fixture.PlcUiAdapter.IsPlcConflictOpen.Should().BeTrue();
		_viewModel.PlcLink.View.Kind.Should().Be(PlcLinkKind.Conflict);

		picker.SetResult(_filePath);
		await open;
		await WaitUntilAsync(() => _conflictDialogCount == 1);

		_viewModel.RecipeFile.CurrentFilePath.Should().Be(_filePath);
		_fixture.S7Service.ReadRecipeFromPlcCallCount.Should().Be(2, "the flow end compares again");
		_dialogLocalStepCounts.Should().Equal(FileStepCount);
		await WaitUntilAsync(() => _fixture.PlcSyncService.WritePauseEnds.Count > 0);
		_fixture.PlcSyncService.WritePauseEnds.Should().ContainSingle()
			.Which.Recipe!.StepCount.Should().Be(FileStepCount, "only the answer writes the file recipe");
	}

	[AvaloniaFact]
	public async Task ConflictBetweenThePromptAndThePicker_WaitsUntilTheOpenFlowEnds()
	{
		var prompt = new TaskCompletionSource<UnsavedChangesChoice>();
		var promptEntered = new TaskCompletionSource();
		_viewModel.RecipeFile.UnsavedChangesInteraction.RegisterHandler(async context =>
		{
			promptEntered.TrySetResult();
			context.SetOutput(await prompt.Task);
		});
		var dialogsAtThePicker = -1;
		_viewModel.RecipeFile.OpenFileInteraction.RegisterHandler(context =>
		{
			dialogsAtThePicker = _conflictDialogCount;
			context.SetOutput(null);
		});
		AnswerConflict(PlcConflictChoice.KeepLocal);
		var open = _viewModel.RecipeFile.LoadRecipeCommand.Execute().ToTask();
		await WaitUntilAsync(() => promptEntered.Task.IsCompleted);

		await RaiseConflictAsync();
		await SettleAsync();
		_conflictDialogCount.Should().Be(0, "the conflict waits behind the prompt");

		prompt.SetResult(UnsavedChangesChoice.DontSave);
		await open;
		await WaitUntilAsync(() => _conflictDialogCount == 1);

		dialogsAtThePicker.Should().Be(0, "the gap between the prompt and its picker is part of the flow");
	}

	[AvaloniaFact]
	public async Task ReconnectTakeDuringAFlow_WaitsAsAConflict_ThenTakesWhenTheFlowEnds()
	{
		_fixture.Coordinator.NewRecipe().IsSuccess.Should().BeTrue();
		_fixture.Session.MarkSaved();
		var picker = new TaskCompletionSource<string?>();
		_viewModel.RecipeFile.OpenFileInteraction
			.RegisterHandler(async context => context.SetOutput(await picker.Task));
		AnswerConflict(PlcConflictChoice.KeepLocal);
		var open = _viewModel.RecipeFile.LoadRecipeCommand.Execute().ToTask();
		ArrangePlcRecipe(RecipeStubs.WithSteps(RecipeTestDriver.WaitActionId, PlcStepCount));

		await ReconnectAsync();
		await WaitUntilAsync(() => _fixture.PlcUiAdapter.IsPlcConflictOpen);
		await SettleAsync();

		_fixture.Coordinator.CurrentRecipe.StepCount.Should().Be(0, "a take behind an open picker would hide");
		_conflictDialogCount.Should().Be(0);

		picker.SetResult(null);
		await open;
		await WaitUntilAsync(() => _fixture.PlcSyncService.WritePauseEnds.Count > 0);

		_fixture.Coordinator.CurrentRecipe.StepCount.Should().Be(PlcStepCount);
		_viewModel.RecipeFile.IsTakenFromPlc.Should().BeTrue();
		_conflictDialogCount.Should().Be(0);
	}

	[AvaloniaFact]
	public async Task RunStartsWhileTheDialogIsOpen_LoadFromPlcStillTakes()
	{
		_fixture.Session.MarkSaved();
		_viewModel.ConflictFlow.ResolveConflictInteraction.RegisterHandler(context =>
		{
			_fixture.SetRecipeActive(true);
			context.SetOutput(PlcConflictChoice.LoadFromPlc);
		});

		await RaiseConflictAsync();
		await WaitUntilAsync(() => _fixture.PlcSyncService.WritePauseEnds.Count > 0 && !_viewModel.IsBusy);

		_fixture.PlcUiAdapter.IsRecipeActive.Should().BeTrue();
		_fixture.Coordinator.CurrentRecipe.StepCount.Should().Be(PlcStepCount);
		_viewModel.RecipeFile.IsTakenFromPlc.Should().BeTrue();
	}

	[AvaloniaFact]
	public async Task CloseRequestWhileTheConflictDialogIsOpen_IsIgnored_AndTheDialogStays()
	{
		ShowWindow();
		_fixture.Session.MarkSaved();
		await RaiseConflictAsync();
		await WaitUntilAsync(() => ConflictDialogs().Count == 1);
		var dialog = ConflictDialogs()[0];

		_window!.Close();
		await SettleAsync();

		_window.IsVisible.Should().BeTrue();
		dialog.IsVisible.Should().BeTrue("a close request does not answer the conflict");
		ConflictDialogs().Should().ContainSingle().Which.Should().BeSameAs(dialog);
		_fixture.PlcUiAdapter.IsSyncEnabled.Should().BeTrue();
		_turnOffReasons.Should().BeEmpty();
	}

	[AvaloniaFact]
	public async Task CloseRequestWhileTheOpenPickerIsOpen_IsIgnored()
	{
		ShowWindow();
		_fixture.Session.MarkSaved();
		var picker = new TaskCompletionSource<string?>();
		_viewModel.RecipeFile.OpenFileInteraction
			.RegisterHandler(async context => context.SetOutput(await picker.Task));
		var open = _viewModel.RecipeFile.LoadRecipeCommand.Execute().ToTask();
		Dispatcher.UIThread.RunJobs();

		_window!.Close();
		await SettleAsync();

		_window.IsVisible.Should().BeTrue("the picker is in front, so the close request is ignored");
		picker.SetResult(null);
		await open;
		await SettleAsync();
		_window.IsVisible.Should().BeTrue("an ignored close request is not kept");
	}

	private void ShowWindow()
	{
		_viewModel.RecipeGrid.Initialize();
		_window = new MainWindowView { ViewModel = _viewModel };
		_window.Show();
		Dispatcher.UIThread.RunJobs();
	}

	private List<PlcConflictDialog> ConflictDialogs()
	{
		return [.. _window!.OwnedWindows.OfType<PlcConflictDialog>().Where(dialog => dialog.IsVisible)];
	}

	private async Task WriteRecipeFileAsync(int stepCount)
	{
		var recipe = RecipeStubs.WithSteps(RecipeTestDriver.WaitActionId, stepCount);
		(await _fixture.CsvService.SaveAsync(recipe, _filePath)).IsSuccess.Should().BeTrue();
	}

	/// <summary>
	/// Answers each conflict dialog in turn and records the step count it showed for the screen recipe.
	/// </summary>
	private void AnswerConflict(params PlcConflictChoice[] answers)
	{
		var pending = new Queue<PlcConflictChoice>(answers);
		_viewModel.ConflictFlow.ResolveConflictInteraction.RegisterHandler(context =>
		{
			_conflictDialogCount++;
			_dialogLocalStepCounts.Add(context.Input.LocalStepCount);
			context.SetOutput(pending.Dequeue());
		});
	}

	private void AnswerPrompt(UnsavedChangesChoice choice)
	{
		_viewModel.RecipeFile.UnsavedChangesInteraction.RegisterHandler(context => context.SetOutput(choice));
	}

	private void ArrangePlcRecipe(Recipe plcRecipe)
	{
		_fixture.S7Service.ManagingAreaToReturn =
			new PlcManagingAreaState(Committed: true, RecipeLines: plcRecipe.StepCount);
		_fixture.S7Service.RecipeToReturn = plcRecipe;
	}

	/// <summary>Turns sync on over the screen recipe and raises a reconnect whose PLC recipe differs.</summary>
	private async Task RaiseConflictAsync()
	{
		ArrangePlcRecipe(RecipeStubs.WithSteps(RecipeTestDriver.WaitActionId, PlcStepCount));
		var raisedBefore = _conflictsRaised;

		await ReconnectAsync();
		await WaitUntilAsync(() => _conflictsRaised > raisedBefore);
	}

	private async Task ReconnectAsync()
	{
		(await _fixture.PlcUiAdapter.EnableSync()).IsSuccess.Should().BeTrue();
		_fixture.S7Service.RaiseStateChanged(PlcConnectionState.Connected);
	}

	/// <summary>
	/// The stub sync service emits no snapshots, so a test pushes the one the real coordinator would.
	/// </summary>
	private void PushLink(bool isWritePaused)
	{
		_fixture.PlcSyncService.PushPlcState(new PlcSessionSnapshot(
			PlcConnectionState.Connected,
			PlcSyncStatus.Idle,
			IsSyncEnabled: true,
			IsWritePaused: isWritePaused));
		Dispatcher.UIThread.RunJobs();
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
