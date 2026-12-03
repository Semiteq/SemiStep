using System.Collections.Concurrent;
using System.Reactive.Linq;
using System.Windows.Input;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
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
using SemiStep.UI.RecipeFile;

using Xunit;

using MainWindowView = SemiStep.UI.MainWindow.MainWindow;

namespace SemiStep.Tests.UI.MainWindow;

/// <summary>The conflict take and the reconnect take: the prompt, the read again, and the untitled result.</summary>
[Trait("Component", "UI")]
[Trait("Area", "PlcConflict")]
[Trait("Category", "Integration")]
public sealed class PlcRecipeTakeTests : IAsyncLifetime
{
	private const string TitlePrefix = "SemiStep - ";
	private const int PlcStepCount = 3;

	private readonly UIFixture _fixture = new();
	private readonly ConcurrentQueue<IError> _turnOffReasons = new();
	private readonly string _savedAsFilePath =
		Path.Combine(Path.GetTempPath(), $"take-saved-as-{Guid.NewGuid():N}.csv");
	private MainWindowViewModel _viewModel = null!;
	private IDisposable? _turnOffSubscription;
	private int _conflictDialogCount;
	private int _promptCount;

	private static string PlcRecipeTitle => TitlePrefix + Resources.WindowTitlePlcRecipe + " *";

	public async ValueTask InitializeAsync()
	{
		await _fixture.InitializeAsync();
		_fixture.SeedRecipe(2);
		_viewModel = _fixture.CreateMainWindowViewModel();
		_turnOffSubscription = _fixture.Plc.SyncTurnOffs.Subscribe(_turnOffReasons.Enqueue);
	}

	public async ValueTask DisposeAsync()
	{
		_turnOffSubscription?.Dispose();
		_viewModel.Dispose();
		await _fixture.DisposeAsync();
		File.Delete(_savedAsFilePath);
	}

	[AvaloniaFact]
	public async Task Clean_TakesTheRecipeReadAgain_UntitledAndUnsaved_WithNothingWrittenBack()
	{
		_fixture.Session.MarkSaved();
		var newerPlcRecipe = RecipeStubs.WithSteps(RecipeTestDriver.WaitActionId, PlcStepCount + 1);
		AnswerConflict(() => _fixture.S7Service.RecipeToReturn = newerPlcRecipe, PlcConflictChoice.LoadFromPlc);

		await RaiseConflictAsync();
		await WaitForPauseEndAsync();

		_fixture.Coordinator.CurrentRecipe.StepCount.Should().Be(newerPlcRecipe.StepCount);
		_fixture.Coordinator.IsDirty.Should().BeTrue();
		_fixture.Session.CanUndo.Should().BeFalse();
		_fixture.PlcSyncService.WritePauseEnds.Should().ContainSingle().Which.Recipe.Should().BeNull();
		_viewModel.RecipeFile.CurrentFilePath.Should().BeNull();
		_viewModel.RecipeFile.IsTakenFromPlc.Should().BeTrue();
		_viewModel.WindowTitle.Should().Be(PlcRecipeTitle);
		_viewModel.IsBusy.Should().BeFalse();
		_promptCount.Should().Be(0);
	}

	[AvaloniaFact]
	public async Task Dirty_AsksFirst_AndDontSaveTakes_ClearingUndoAndRedo()
	{
		_fixture.Coordinator.Undo().IsSuccess.Should().BeTrue();
		_fixture.Session.CanRedo.Should().BeTrue();
		AnswerPrompt(UnsavedChangesChoice.DontSave);
		AnswerConflict(null, PlcConflictChoice.LoadFromPlc);

		await RaiseConflictAsync();
		await WaitForPauseEndAsync();

		_promptCount.Should().Be(1);
		_fixture.Coordinator.CurrentRecipe.StepCount.Should().Be(PlcStepCount);
		_fixture.Session.CanUndo.Should().BeFalse();
		_fixture.Session.CanRedo.Should().BeFalse();
		_viewModel.WindowTitle.Should().Be(PlcRecipeTitle);
	}

	[AvaloniaFact]
	public async Task Dirty_SaveOnAnUntitledRecipe_SavesAsFirst_ThenTakes()
	{
		var screenStepCount = _fixture.Coordinator.CurrentRecipe.StepCount;
		AnswerPrompt(UnsavedChangesChoice.Save);
		_viewModel.RecipeFile.SaveFileInteraction.RegisterHandler(context => context.SetOutput(_savedAsFilePath));
		AnswerConflict(null, PlcConflictChoice.LoadFromPlc);

		await RaiseConflictAsync();
		await WaitForPauseEndAsync();

		var saved = await _fixture.CsvService.LoadAsync(_savedAsFilePath);
		saved.Value.StepCount.Should().Be(screenStepCount, "the screen recipe was saved before the take");
		_fixture.Coordinator.CurrentRecipe.StepCount.Should().Be(PlcStepCount);
		_viewModel.RecipeFile.CurrentFilePath.Should().BeNull();
		_viewModel.WindowTitle.Should().Be(PlcRecipeTitle);
	}

	[AvaloniaFact]
	public async Task Dirty_CancelInThePrompt_ShowsTheConflictDialogAgain()
	{
		var screenRecipe = _fixture.Coordinator.CurrentRecipe;
		AnswerPrompt(UnsavedChangesChoice.Cancel);
		AnswerConflict(null, PlcConflictChoice.LoadFromPlc, PlcConflictChoice.KeepLocal);

		await RaiseConflictAsync();
		await WaitForPauseEndAsync();

		ShouldHaveReturnedToTheDialog(screenRecipe);
	}

	[AvaloniaTheory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task Dirty_SaveThatIsCancelledOrFails_ShowsTheConflictDialogAgain(bool isPickerCancelled)
	{
		var screenRecipe = _fixture.Coordinator.CurrentRecipe;
		var path = isPickerCancelled
			? null
			: Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}", "recipe.csv");
		AnswerPrompt(UnsavedChangesChoice.Save);
		_viewModel.RecipeFile.SaveFileInteraction.RegisterHandler(context => context.SetOutput(path));
		AnswerConflict(null, PlcConflictChoice.LoadFromPlc, PlcConflictChoice.KeepLocal);

		await RaiseConflictAsync();
		await WaitForPauseEndAsync();

		ShouldHaveReturnedToTheDialog(screenRecipe);
	}

	[AvaloniaFact]
	public async Task EditDuringTheRead_AsksBeforeTaking()
	{
		_fixture.Session.MarkSaved();
		var gate = new ReadGate();
		AnswerPrompt(UnsavedChangesChoice.DontSave);
		AnswerConflict(() => _fixture.S7Service.ManagingAreaReadGate = gate, PlcConflictChoice.LoadFromPlc);
		await RaiseConflictAsync();
		await WaitUntilAsync(() => _viewModel.IsBusy);

		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId).IsSuccess.Should().BeTrue();
		_fixture.S7Service.ManagingAreaReadGate = null;
		gate.Release();
		await WaitForPauseEndAsync();

		_promptCount.Should().Be(1, "the screen gained an unsaved change during the read");
		_fixture.Coordinator.CurrentRecipe.StepCount.Should().Be(PlcStepCount);
	}

	[AvaloniaFact]
	public async Task TheTakeRead_DisablesTheOrientationToggle_UntilItEnds()
	{
		_fixture.Session.MarkSaved();
		var gate = new ReadGate();
		AnswerConflict(() => _fixture.S7Service.ManagingAreaReadGate = gate, PlcConflictChoice.LoadFromPlc);
		ICommand toggle = _viewModel.ToggleOrientationCommand;
		toggle.CanExecute(null).Should().BeTrue("precondition");

		await RaiseConflictAsync();
		await WaitUntilAsync(() => _viewModel.IsBusy);

		toggle.CanExecute(null).Should().BeFalse("a flip must not interleave with the take read");
		_fixture.S7Service.ManagingAreaReadGate = null;
		gate.Release();
		await WaitForPauseEndAsync();
		await WaitUntilAsync(() => !_viewModel.IsBusy);
		toggle.CanExecute(null).Should().BeTrue();
	}

	[AvaloniaFact]
	public async Task ReadAgainFails_ChangesNothing_ReportsIt_AndDeclaresLinkLoss()
	{
		_fixture.Session.MarkSaved();
		var screenRecipe = _fixture.Coordinator.CurrentRecipe;
		var titleBefore = _viewModel.WindowTitle;
		AnswerConflict(() => _fixture.S7Service.ManagingAreaToReturn = null, PlcConflictChoice.LoadFromPlc);

		await RaiseConflictAsync();
		await WaitUntilAsync(() => _fixture.S7Service.DeclareLinkLostCallCount > 0);

		_fixture.Coordinator.CurrentRecipe.Should().BeSameAs(screenRecipe);
		_viewModel.WindowTitle.Should().Be(titleBefore);
		_fixture.PlcSyncService.WritePauseEnds.Should().BeEmpty();
		_fixture.PlcUiAdapter.IsSyncEnabled.Should().BeTrue();
		_viewModel.IsBusy.Should().BeFalse();
		ShouldReportTheTakeReadFailure();

		_fixture.PlcSyncService.PushFault(new ConnectionLostError());
		Dispatcher.UIThread.RunJobs();

		ShouldReportTheTakeReadFailure();
	}

	[AvaloniaFact]
	public async Task ReadThatNeverReturns_EndsTheBusyLookAtTheBound()
	{
		_fixture.Session.MarkSaved();
		var screenRecipe = _fixture.Coordinator.CurrentRecipe;
		var gate = new ReadGate();
		AnswerConflict(
			() =>
			{
				_fixture.S7Service.ManagingAreaReadGate = gate;
				_fixture.S7Service.ManagingAreaReadIgnoresCancellation = true;
			},
			PlcConflictChoice.LoadFromPlc);
		await RaiseConflictAsync();
		await WaitUntilAsync(() => _viewModel.IsBusy);
		_viewModel.PlcLink.View.Kind.Should().Be(PlcLinkKind.TakeReading);

		_fixture.Scheduler.AdvanceBy(PlcRecipeTake.ReadBound - TimeSpan.FromMilliseconds(1));
		Dispatcher.UIThread.RunJobs();
		_viewModel.IsBusy.Should().BeTrue();
		_fixture.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(1));
		await WaitUntilAsync(() => !_viewModel.IsBusy);

		_fixture.Coordinator.CurrentRecipe.Should().BeSameAs(screenRecipe);
		_fixture.S7Service.DeclareLinkLostCallCount.Should().Be(1);
		_viewModel.PlcLink.View.Kind.Should().NotBe(PlcLinkKind.TakeReading);
		ShouldReportTheTakeReadFailure();
		gate.Release();
	}

	[AvaloniaFact]
	public async Task PlcRecipeNowIdentical_EndsInSync_WithoutAWrite()
	{
		_fixture.Session.MarkSaved();
		var screenRecipe = _fixture.Coordinator.CurrentRecipe;
		AnswerConflict(
			() => _fixture.S7Service.RecipeToReturn = RecipeStubs.DeepCopy(screenRecipe),
			PlcConflictChoice.LoadFromPlc);

		await RaiseConflictAsync();
		await WaitForPauseEndAsync();

		_fixture.PlcSyncService.WritePauseEnds.Should().ContainSingle().Which.Recipe.Should().BeNull();
		_fixture.PlcSyncService.Snapshot.SyncStatus.Should().Be(PlcSyncStatus.Synced);
		_fixture.Coordinator.CurrentRecipe.Should().BeSameAs(screenRecipe);
		_viewModel.RecipeFile.IsTakenFromPlc.Should().BeFalse();
	}

	[AvaloniaTheory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task PlcRecipeGone_EndsWithAWriteOfTheScreenRecipe_AndSaysSo(bool committed)
	{
		_fixture.Session.MarkSaved();
		var screenRecipe = _fixture.Coordinator.CurrentRecipe;
		AnswerConflict(
			() =>
			{
				_fixture.S7Service.ManagingAreaToReturn = new PlcManagingAreaState(committed, RecipeLines: 0);
				_fixture.S7Service.RecipeToReturn = Recipe.Empty;
			},
			PlcConflictChoice.LoadFromPlc);

		await RaiseConflictAsync();
		await WaitForPauseEndAsync();

		_fixture.PlcSyncService.WritePauseEnds.Should().ContainSingle().Which.Recipe.Should().BeSameAs(screenRecipe);
		_fixture.Coordinator.CurrentRecipe.Should().BeSameAs(screenRecipe);
		_fixture.MessagePanel.Entries.Should().Contain(entry =>
			entry.Severity == MessageSeverity.Warning
			&& entry.Message == ReasonLocalizer.Localize(new PlcRecipeAbsentWarning()));
	}

	[AvaloniaFact]
	public async Task CheckFails_ChangesNothing_AndTurnsSyncOff()
	{
		_fixture.Session.MarkSaved();
		var screenRecipe = _fixture.Coordinator.CurrentRecipe;
		var titleBefore = _viewModel.WindowTitle;
		AnswerConflict(
			() => _fixture.S7Service.RecipeToReturn = RecipeStubs.LoopsNestedDeeperThanLimit(),
			PlcConflictChoice.LoadFromPlc);

		await RaiseConflictAsync();
		await WaitForSyncOffAsync();

		_turnOffReasons.OfType<PlcRecipeNotLoadedError>().Should().ContainSingle();
		_fixture.Coordinator.CurrentRecipe.Should().BeSameAs(screenRecipe);
		_viewModel.WindowTitle.Should().Be(titleBefore);
		_viewModel.RecipeFile.IsTakenFromPlc.Should().BeFalse();
		_fixture.PlcSyncService.WritePauseEnds.Should().BeEmpty();
	}

	[AvaloniaFact]
	public async Task AfterAFailedWrite_ShowsConnected()
	{
		_fixture.Session.MarkSaved();
		AnswerConflict(
			() => _fixture.PlcSyncService.PushPlcState(
				new PlcSessionSnapshot(PlcConnectionState.Connected, PlcSyncStatus.Failed, IsSyncEnabled: true)),
			PlcConflictChoice.LoadFromPlc);

		await RaiseConflictAsync();
		await WaitForPauseEndAsync();
		Dispatcher.UIThread.RunJobs();

		_viewModel.PlcLink.View.Kind.Should().Be(PlcLinkKind.Connected);
	}

	[AvaloniaFact]
	public async Task AfterATake_SaveOpensSaveAs_AndTheNameEndsOnlyWhenItSucceeds()
	{
		await TakeCleanAsync();
		var pickedPaths = new Queue<string?>([null, _savedAsFilePath]);
		var saveAsCount = 0;
		_viewModel.RecipeFile.SaveFileInteraction.RegisterHandler(context =>
		{
			saveAsCount++;
			context.SetOutput(pickedPaths.Dequeue());
		});

		(await _viewModel.RecipeFile.SaveRecipeCommand.Execute()).Should().BeFalse();

		saveAsCount.Should().Be(1);
		_viewModel.WindowTitle.Should().Be(PlcRecipeTitle, "a cancelled save keeps the name");

		(await _viewModel.RecipeFile.SaveRecipeCommand.Execute()).Should().BeTrue();

		saveAsCount.Should().Be(2);
		_viewModel.RecipeFile.IsTakenFromPlc.Should().BeFalse();
		_viewModel.WindowTitle.Should().Be(TitlePrefix + Path.GetFileNameWithoutExtension(_savedAsFilePath));
	}

	[AvaloniaFact]
	public async Task AfterATake_New_EndsTheName()
	{
		await TakeCleanAsync();
		AnswerPrompt(UnsavedChangesChoice.DontSave);

		await _viewModel.RecipeFile.NewRecipeCommand.Execute();

		_viewModel.RecipeFile.IsTakenFromPlc.Should().BeFalse();
		_viewModel.WindowTitle.Should().Be(TitlePrefix + Resources.WindowTitleNewRecipe);
	}

	[AvaloniaFact]
	public async Task KeyDuringTheTake_ChangesNothing()
	{
		_viewModel.RecipeGrid.Initialize();
		var window = new MainWindowView { ViewModel = _viewModel };
		window.Show();
		Dispatcher.UIThread.RunJobs();
		try
		{
			_fixture.Session.MarkSaved();
			var gate = new ReadGate();
			AnswerConflict(() => _fixture.S7Service.ManagingAreaReadGate = gate, PlcConflictChoice.LoadFromPlc);
			await RaiseConflictAsync();
			await WaitUntilAsync(() => _viewModel.IsBusy);
			var overlay = window.FindControl<Panel>("BusyOverlay");
			overlay.Should().NotBeNull();
			overlay.IsVisible.Should().BeTrue();
			_viewModel.RecipeGrid.UpdateSelection([0]);
			var screenRecipe = _fixture.Coordinator.CurrentRecipe;

			window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
			window.KeyPressQwerty(PhysicalKey.N, RawInputModifiers.Control | RawInputModifiers.Shift);
			Dispatcher.UIThread.RunJobs();

			_fixture.Coordinator.CurrentRecipe.Should().BeSameAs(screenRecipe);
			window.OwnedWindows.Should().BeEmpty();
			gate.Release();
			await WaitForPauseEndAsync();
			_fixture.Coordinator.CurrentRecipe.StepCount.Should().Be(PlcStepCount);
		}
		finally
		{
			_fixture.Session.MarkSaved();
			window.Close();
		}
	}

	[AvaloniaFact]
	public async Task ReconnectTake_LoadsUntitledAndUnsaved_WithoutAReadAgain()
	{
		_fixture.Coordinator.NewRecipe().IsSuccess.Should().BeTrue();
		ArrangePlcRecipe(RecipeStubs.WithSteps(RecipeTestDriver.WaitActionId, PlcStepCount));

		await ReconnectAsync();
		await WaitForPauseEndAsync();

		_fixture.Coordinator.CurrentRecipe.StepCount.Should().Be(PlcStepCount);
		_fixture.Coordinator.IsDirty.Should().BeTrue();
		_fixture.Session.CanUndo.Should().BeFalse();
		_fixture.PlcSyncService.WritePauseEnds.Should().ContainSingle().Which.Recipe.Should().BeNull();
		_fixture.S7Service.ReadRecipeFromPlcCallCount.Should().Be(1);
		_viewModel.RecipeFile.IsTakenFromPlc.Should().BeTrue();
		_viewModel.WindowTitle.Should().Be(PlcRecipeTitle);
	}

	[AvaloniaFact]
	public async Task ReconnectTake_OverAnEmptyRecipeWithUnsavedChanges_RaisesTheConflictInstead()
	{
		_fixture.Session.MarkSaved();
		_fixture.Coordinator.RemoveSteps([0, 1]).IsSuccess.Should().BeTrue();
		AnswerConflict(null, PlcConflictChoice.KeepLocal);
		ArrangePlcRecipe(RecipeStubs.WithSteps(RecipeTestDriver.WaitActionId, PlcStepCount));

		await ReconnectAsync();
		await WaitUntilAsync(() => _conflictDialogCount == 1);

		_fixture.Coordinator.CurrentRecipe.StepCount.Should().Be(0);
		_viewModel.RecipeFile.IsTakenFromPlc.Should().BeFalse();
	}

	[AvaloniaFact]
	public async Task ReconnectTake_FailingTheCheck_ChangesNothing_AndTurnsSyncOff()
	{
		_fixture.Coordinator.NewRecipe().IsSuccess.Should().BeTrue();
		var titleBefore = _viewModel.WindowTitle;
		ArrangePlcRecipe(RecipeStubs.LoopsNestedDeeperThanLimit());

		await ReconnectAsync();
		await WaitForSyncOffAsync();

		_turnOffReasons.OfType<PlcRecipeNotLoadedError>().Should().ContainSingle();
		_fixture.Coordinator.CurrentRecipe.StepCount.Should().Be(0);
		_viewModel.RecipeFile.IsTakenFromPlc.Should().BeFalse();
		_viewModel.WindowTitle.Should().Be(titleBefore);
	}

	[AvaloniaFact]
	public async Task CloseRequestDuringTheTake_IsRefused()
	{
		_viewModel.RecipeGrid.Initialize();
		var window = new MainWindowView { ViewModel = _viewModel };
		window.Show();
		Dispatcher.UIThread.RunJobs();
		try
		{
			_fixture.Session.MarkSaved();
			var gate = new ReadGate();
			AnswerConflict(() => _fixture.S7Service.ManagingAreaReadGate = gate, PlcConflictChoice.LoadFromPlc);
			await RaiseConflictAsync();
			await WaitUntilAsync(() => _viewModel.IsBusy);

			window.Close();
			Dispatcher.UIThread.RunJobs();

			window.IsVisible.Should().BeTrue("the busy look refuses a close request");
			window.OwnedWindows.Should().BeEmpty();
			gate.Release();
			await WaitForPauseEndAsync();
		}
		finally
		{
			_fixture.Session.MarkSaved();
			window.Close();
		}
	}

	[AvaloniaTheory]
	[InlineData(UnsavedChangesChoice.DontSave)]
	[InlineData(UnsavedChangesChoice.Cancel)]
	public async Task LinkDropDuringThePrompt_EndsTheTake_WithoutAReadOrTheDialogAgain(UnsavedChangesChoice choice)
	{
		var screenRecipe = _fixture.Coordinator.CurrentRecipe;
		var readsAtThePrompt = -1;
		_viewModel.RecipeFile.UnsavedChangesInteraction.RegisterHandler(context =>
		{
			_promptCount++;
			readsAtThePrompt = _fixture.S7Service.ReadManagingAreaCallCount;
			_fixture.S7Service.RaiseStateChanged(PlcConnectionState.Disconnected);
			context.SetOutput(choice);
		});
		AnswerConflict(null, PlcConflictChoice.LoadFromPlc, PlcConflictChoice.KeepLocal);

		await RaiseConflictAsync();
		await WaitUntilAsync(() => _promptCount == 1);
		await SettleAsync();

		_fixture.S7Service.ReadManagingAreaCallCount.Should().Be(readsAtThePrompt, "a stale conflict reads nothing");
		_conflictDialogCount.Should().Be(1, "a stale conflict dialog is not shown again");
		_fixture.Coordinator.CurrentRecipe.Should().BeSameAs(screenRecipe);
		_fixture.PlcSyncService.WritePauseEnds.Should().BeEmpty();
		_viewModel.IsBusy.Should().BeFalse();
	}

	[AvaloniaFact]
	public async Task FailedReadOfAStaleConflict_LeavesTheNextLinkLossReported()
	{
		_fixture.Session.MarkSaved();
		var gate = new ReadGate();
		AnswerConflict(() => _fixture.S7Service.ManagingAreaReadGate = gate, PlcConflictChoice.LoadFromPlc);
		await RaiseConflictAsync();
		await WaitUntilAsync(() => _viewModel.IsBusy);

		_fixture.S7Service.RaiseStateChanged(PlcConnectionState.Disconnected);
		_fixture.S7Service.ManagingAreaToReturn = null;
		gate.Release();
		await WaitUntilAsync(() => !_viewModel.IsBusy);
		ShouldReportTheTakeReadFailure();
		_fixture.S7Service.DeclareLinkLostCallCount.Should().Be(0);

		_fixture.PlcSyncService.PushFault(new ConnectionLostError());
		Dispatcher.UIThread.RunJobs();

		ShouldReportTheLinkLoss();
	}

	[AvaloniaFact]
	public async Task LinkLossAfterTheDroppedOne_IsReported()
	{
		_fixture.Session.MarkSaved();
		AnswerConflict(() => _fixture.S7Service.ManagingAreaToReturn = null, PlcConflictChoice.LoadFromPlc);
		await RaiseConflictAsync();
		await WaitUntilAsync(() => _fixture.S7Service.DeclareLinkLostCallCount > 0);
		_fixture.PlcSyncService.PushFault(new ConnectionLostError());
		Dispatcher.UIThread.RunJobs();
		ShouldReportTheTakeReadFailure();

		_fixture.PlcSyncService.PushFault(new ConnectionLostError());
		Dispatcher.UIThread.RunJobs();

		ShouldReportTheLinkLoss();
	}

	[AvaloniaFact]
	public async Task Dirty_SaveOnARecipeWithAFile_SavesToIt_ThenTakes()
	{
		(await _fixture.CsvService.SaveAsync(_fixture.Coordinator.CurrentRecipe, _savedAsFilePath)).IsSuccess
			.Should().BeTrue();
		_fixture.Session.MarkSaved();
		_viewModel.RecipeFile.OpenFileInteraction.RegisterHandler(context => context.SetOutput(_savedAsFilePath));
		await _viewModel.RecipeFile.LoadRecipeCommand.Execute();
		_viewModel.RecipeFile.CurrentFilePath.Should().Be(_savedAsFilePath);
		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId).IsSuccess.Should().BeTrue();
		var editedStepCount = _fixture.Coordinator.CurrentRecipe.StepCount;
		var saveAsCount = 0;
		_viewModel.RecipeFile.SaveFileInteraction.RegisterHandler(context =>
		{
			saveAsCount++;
			context.SetOutput(null);
		});
		AnswerPrompt(UnsavedChangesChoice.Save);
		AnswerConflict(null, PlcConflictChoice.LoadFromPlc);

		await RaiseConflictAsync();
		await WaitForPauseEndAsync();

		saveAsCount.Should().Be(0, "a recipe with a file saves to it");
		(await _fixture.CsvService.LoadAsync(_savedAsFilePath)).Value.StepCount.Should().Be(editedStepCount);
		_fixture.Coordinator.CurrentRecipe.StepCount.Should().Be(PlcStepCount);
		_viewModel.RecipeFile.CurrentFilePath.Should().BeNull();
		_viewModel.WindowTitle.Should().Be(PlcRecipeTitle);
	}

	private async Task TakeCleanAsync()
	{
		_fixture.Session.MarkSaved();
		AnswerConflict(null, PlcConflictChoice.LoadFromPlc);
		await RaiseConflictAsync();
		await WaitForPauseEndAsync();
		_viewModel.WindowTitle.Should().Be(PlcRecipeTitle);
	}

	private void ShouldHaveReturnedToTheDialog(Recipe screenRecipe)
	{
		_conflictDialogCount.Should().Be(2);
		_promptCount.Should().Be(1);
		_fixture.Coordinator.CurrentRecipe.Should().BeSameAs(screenRecipe);
		_fixture.PlcSyncService.WritePauseEnds.Should().ContainSingle("the second answer keeps the local recipe")
			.Which.Recipe.Should().BeSameAs(screenRecipe);
		_viewModel.RecipeFile.IsTakenFromPlc.Should().BeFalse();
	}

	private void ShouldReportTheLinkLoss()
	{
		_fixture.MessagePanel.Entries.Should().Contain(entry =>
			entry.Message == ReasonLocalizer.Localize(new ConnectionLostError()));
	}

	private static async Task SettleAsync()
	{
		for (var i = 0; i < 10; i++)
		{
			Dispatcher.UIThread.RunJobs();
			await Task.Delay(10, TestContext.Current.CancellationToken);
		}
	}

	private void ShouldReportTheTakeReadFailure()
	{
		_fixture.MessagePanel.Entries.Should().Contain(entry =>
			entry.Severity == MessageSeverity.Error
			&& entry.Message == ReasonLocalizer.Localize(new PlcTakeReadFailedError(isLinkLossDeclared: true)));
	}

	/// <summary>Answers each conflict dialog in turn; <paramref name="beforeAnswer"/> runs inside every one.</summary>
	private void AnswerConflict(Action? beforeAnswer, params PlcConflictChoice[] answers)
	{
		var pending = new Queue<PlcConflictChoice>(answers);
		_viewModel.ConflictFlow.ResolveConflictInteraction.RegisterHandler(context =>
		{
			_conflictDialogCount++;
			beforeAnswer?.Invoke();
			context.SetOutput(pending.Dequeue());
		});
	}

	private void AnswerPrompt(UnsavedChangesChoice choice)
	{
		_viewModel.RecipeFile.UnsavedChangesInteraction.RegisterHandler(context =>
		{
			_promptCount++;
			context.SetOutput(choice);
		});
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
		var conflictRaised = false;
		_fixture.Plc.PlcRecipeConflictDetected += _ => conflictRaised = true;

		await ReconnectAsync();
		await WaitUntilAsync(() => conflictRaised);
	}

	private async Task ReconnectAsync()
	{
		(await _fixture.PlcUiAdapter.EnableSync()).IsSuccess.Should().BeTrue();
		_fixture.S7Service.RaiseStateChanged(PlcConnectionState.Connected);
	}

	private Task WaitForPauseEndAsync()
	{
		return WaitUntilAsync(() => _fixture.PlcSyncService.WritePauseEnds.Count > 0 && !_viewModel.IsBusy);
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
