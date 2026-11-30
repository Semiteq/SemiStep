using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

using AwesomeAssertions;

using FluentResults;

using SemiStep.Core.Plc.S7.Protocol;
using SemiStep.Core.Plc.State;
using SemiStep.Core.Plc.Sync;
using SemiStep.Tests.Core.Helpers;
using SemiStep.Tests.Helpers;
using SemiStep.Tests.UI.Helpers;

using SemiStep.UI.MainWindow;
using SemiStep.UI.Plc;
using SemiStep.UI.RecipeFile;
using SemiStep.UI.ShutdownService;

using Xunit;

using MainWindowView = SemiStep.UI.MainWindow.MainWindow;

namespace SemiStep.Tests.UI.MainWindow;

/// <summary>Exit while sync is on and the PLC lacks the screen recipe: the send, the exit dialog and its reasons.</summary>
[Trait("Component", "UI")]
[Trait("Area", "ExitFlow")]
[Trait("Category", "Integration")]
public sealed class PlcExitFlowTests : IAsyncLifetime
{
	private static readonly PlcSessionSnapshot _connected =
		new(PlcConnectionState.Connected, PlcSyncStatus.Synced, IsSyncEnabled: true);

	private readonly UIFixture _fixture = new();
	private readonly List<PlcExitDialogViewModel> _exitDialogs = [];
	private MainWindowViewModel _viewModel = null!;
	private MainWindowView _window = null!;

	public async ValueTask InitializeAsync()
	{
		await _fixture.InitializeAsync();
		_fixture.SeedRecipe(2);
		_fixture.Session.MarkSaved();
		_viewModel = _fixture.CreateMainWindowViewModel();
		_viewModel.RecipeGrid.Initialize();
		_window = new MainWindowView { ViewModel = _viewModel };
		_window.Show();
		Dispatcher.UIThread.RunJobs();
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

	[AvaloniaFact]
	public async Task NotInSync_SendsTheScreenRecipe_AndClosesOnSuccess()
	{
		ArrangeNotInSync(_connected);
		AnswerExitDialog(PlcExitChoice.Cancel);

		await CloseAsync();

		_window.IsVisible.Should().BeFalse();
		_fixture.PlcSyncService.SendNowCalls.Should().ContainSingle()
			.Which.Should().BeSameAs(_fixture.Coordinator.CurrentRecipe);
		_exitDialogs.Should().BeEmpty();
	}

	[AvaloniaTheory]
	[InlineData(true, true)]
	[InlineData(false, false)]
	public void SyncOffOrInSync_ClosesWithoutASend(bool isSyncEnabled, bool isInSync)
	{
		_fixture.PlcSyncService.SetSyncEnabled(isSyncEnabled);
		_fixture.PlcSyncService.IsInSync = isInSync;
		_fixture.PlcSyncService.PushPlcState(_connected with { IsSyncEnabled = isSyncEnabled });

		_window.Close();
		Dispatcher.UIThread.RunJobs();

		_window.IsVisible.Should().BeFalse();
		_fixture.PlcSyncService.SendNowCalls.Should().BeEmpty();
	}

	[AvaloniaFact]
	public async Task UnsavedChanges_AskFirst_AndCancelSendsNothing()
	{
		ArrangeNotInSync(_connected);

		await _window.HandleExitChoiceAsync(UnsavedChangesChoice.Cancel);

		_window.IsVisible.Should().BeTrue();
		_fixture.PlcSyncService.SendNowCalls.Should().BeEmpty();
	}

	[AvaloniaFact]
	public async Task UnsavedChanges_DontSave_ThenSends_AndCloses()
	{
		ArrangeNotInSync(_connected);
		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId).IsSuccess.Should().BeTrue();

		await _window.HandleExitChoiceAsync(UnsavedChangesChoice.DontSave);

		_fixture.PlcSyncService.SendNowCalls.Should().ContainSingle();
		_window.IsVisible.Should().BeFalse();
	}

	[AvaloniaFact]
	public async Task HeldSend_ShowsTheBusyLookAndTheSendingSlot_AndASuccessClosesTheWindow()
	{
		var send = new TaskCompletionSource<Result>();
		ArrangeNotInSync(_connected, _ => send.Task);

		_window.Close();
		await WaitUntilAsync(() => _viewModel.IsBusy);

		_viewModel.PlcLink.View.Kind.Should().Be(PlcLinkKind.ExitSending);
		_window.FindControl<Panel>("BusyOverlay")!.IsVisible.Should().BeTrue();
		_window.IsVisible.Should().BeTrue();

		send.SetResult(Result.Ok());
		await WaitUntilAsync(() => !_window.IsVisible);

		_exitDialogs.Should().BeEmpty();
	}

	[AvaloniaTheory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task SendPastTheBound_EndsTheBusyLook_AndAsksWithTheIncompleteLine(bool isCancellationHonoured)
	{
		var neverAnswered = new TaskCompletionSource<Result>();
		ArrangeNotInSync(
			_connected,
			ct => isCancellationHonoured ? neverAnswered.Task.WaitAsync(ct) : neverAnswered.Task);
		AnswerExitDialog(PlcExitChoice.Cancel);

		_window.Close();
		await WaitUntilAsync(() => _viewModel.IsBusy);
		_fixture.Scheduler.AdvanceBy(PlcExitCheck.SendBound - TimeSpan.FromMilliseconds(1));
		Dispatcher.UIThread.RunJobs();
		_viewModel.IsBusy.Should().BeTrue();
		_fixture.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(1));
		await WaitUntilAsync(() => _exitDialogs.Count == 1);

		_viewModel.IsBusy.Should().BeFalse();
		_viewModel.PlcLink.View.Kind.Should().NotBe(PlcLinkKind.ExitSending);
		ShouldHaveAsked(PlcExitReason.SendTimedOut, isIncomplete: true);
		_window.IsVisible.Should().BeTrue();
		neverAnswered.SetResult(Result.Ok());
	}

	[AvaloniaTheory]
	[MemberData(nameof(BlockingStates))]
	public async Task WriteNotAllowed_AsksWithTheFirstReason_WithoutASend(
		PlcSessionSnapshot snapshot,
		bool isRecipeActive,
		PlcExitReason expected)
	{
		ArrangeNotInSync(snapshot);
		_fixture.SetRecipeActive(isRecipeActive);
		AnswerExitDialog(PlcExitChoice.Cancel);

		await CloseAsync();

		ShouldHaveAsked(expected, isIncomplete: false);
		_fixture.PlcSyncService.SendNowCalls.Should().BeEmpty();
		_window.IsVisible.Should().BeTrue();
	}

	public static TheoryData<PlcSessionSnapshot, bool, PlcExitReason> BlockingStates()
	{
		var everything = new PlcSessionSnapshot(
			PlcConnectionState.Disconnected,
			PlcSyncStatus.Failed,
			IsSyncEnabled: true,
			IsWritePaused: true,
			PlcNotWrittenCause.Warnings);
		return new TheoryData<PlcSessionSnapshot, bool, PlcExitReason>
		{
			{ everything, true, PlcExitReason.NoLink },
			{ everything with { ConnectionState = PlcConnectionState.Connecting }, false, PlcExitReason.NoLink },
			{ everything with { ConnectionState = PlcConnectionState.Connected }, true, PlcExitReason.Comparing },
			{ _connected with { NotWrittenCause = PlcNotWrittenCause.Warnings }, true, PlcExitReason.Warnings },
			{ _connected with { NotWrittenCause = PlcNotWrittenCause.RunActive }, false, PlcExitReason.RunActive },
			{ _connected, true, PlcExitReason.RunActive }
		};
	}

	[AvaloniaTheory]
	[MemberData(nameof(FailedSends))]
	public async Task FailedSend_AsksWithTheFirstReason_AndTheIncompleteLineOnlyAfterAStartedWrite(
		FailedSendCase failedSend,
		PlcExitReason expected)
	{
		ArrangeNotInSync(
			_connected,
			_ =>
			{
				if (failedSend.IsLinkDropped)
				{
					_fixture.PlcSyncService.PushPlcState(_connected with { ConnectionState = PlcConnectionState.Disconnected });
				}

				var failed = Result.Fail(failedSend.Error);
				return Task.FromResult(failedSend.IsWriteStarted ? failed.WithReason(new PlcRecipeMayBeIncomplete()) : failed);
			});
		AnswerExitDialog(PlcExitChoice.Cancel);

		await CloseAsync();

		ShouldHaveAsked(expected, isIncomplete: failedSend.IsWriteStarted);
		_window.IsVisible.Should().BeTrue();
	}

	public static TheoryData<FailedSendCase, PlcExitReason> FailedSends()
	{
		return new TheoryData<FailedSendCase, PlcExitReason>
		{
			{ new FailedSendCase(new PlcCommandFailedError(), IsLinkDropped: false, IsWriteStarted: true), PlcExitReason.SendFailed },
			{ new FailedSendCase(new NotConnectedError(), IsLinkDropped: false, IsWriteStarted: false), PlcExitReason.SendFailed },
			{ new FailedSendCase(new RecipeActiveError(), IsLinkDropped: false, IsWriteStarted: false), PlcExitReason.RunActive },
			{ new FailedSendCase(new ConnectionLostError(), IsLinkDropped: true, IsWriteStarted: true), PlcExitReason.NoLink },
			{ new FailedSendCase(new ConnectionLostError(), IsLinkDropped: true, IsWriteStarted: false), PlcExitReason.NoLink }
		};
	}

	[AvaloniaFact]
	public async Task CloseWithoutWrite_ClosesAtOnce()
	{
		ArrangeNotInSync(_connected with { ConnectionState = PlcConnectionState.Disconnected });
		AnswerExitDialog(PlcExitChoice.CloseWithoutWrite);

		await CloseAsync();

		_window.IsVisible.Should().BeFalse();
		_fixture.PlcSyncService.SendNowCalls.Should().BeEmpty();
	}

	[AvaloniaFact]
	public async Task Cancel_KeepsTheWindowAndSync_AndALaterCloseChecksAgain()
	{
		ArrangeNotInSync(_connected, _ => Task.FromResult(Result.Fail(new PlcCommandFailedError())));
		AnswerExitDialog(PlcExitChoice.Cancel);

		await CloseAsync();

		_window.IsVisible.Should().BeTrue();
		_fixture.Coordinator.IsSyncEnabled.Should().BeTrue();
		_viewModel.AppFlows.IsIdle.Should().BeTrue();

		await CloseAsync();

		_fixture.PlcSyncService.SendNowCalls.Should().HaveCount(2);
		_exitDialogs.Should().HaveCount(2);
		_window.IsVisible.Should().BeTrue();

		_fixture.PlcSyncService.SendNow = _ => Task.FromResult(Result.Ok());
		await CloseAsync();

		_window.IsVisible.Should().BeFalse("the third close sends again and the send succeeds");
	}

	[AvaloniaFact]
	public async Task RealDialog_TitleBarClose_MeansCancel_AndCancelHasTheFocus()
	{
		ArrangeNotInSync(_connected with { ConnectionState = PlcConnectionState.Disconnected });

		_window.Close();
		var dialog = await WaitForExitDialogAsync();

		var cancelButton = dialog.FindControl<Button>("CancelButton")!;
		await WaitUntilAsync(() => ReferenceEquals(dialog.FocusManager?.GetFocusedElement(), cancelButton));
		dialog.FindControl<TextBlock>("IncompleteWarning")!.IsVisible.Should().BeFalse();

		dialog.Close();
		await WaitUntilAsync(() => _window.OwnedWindows.Count == 0);

		_window.IsVisible.Should().BeTrue();
		_viewModel.AppFlows.IsIdle.Should().BeTrue();
	}

	[AvaloniaTheory]
	[InlineData(PhysicalKey.Escape)]
	[InlineData(PhysicalKey.Enter)]
	public async Task RealDialog_EscapeAndEnter_PressCancel(PhysicalKey key)
	{
		ArrangeNotInSync(_connected with { ConnectionState = PlcConnectionState.Disconnected });
		_window.Close();
		var dialog = await WaitForExitDialogAsync();

		dialog.KeyPressQwerty(key, RawInputModifiers.None);
		await WaitUntilAsync(() => _window.OwnedWindows.Count == 0);

		_window.IsVisible.Should().BeTrue();
	}

	[AvaloniaFact]
	public async Task RealDialog_CloseWithoutWrite_ClosesTheWindow()
	{
		ArrangeNotInSync(_connected with { ConnectionState = PlcConnectionState.Disconnected });
		_window.Close();
		var dialog = await WaitForExitDialogAsync();

		ClickCenter(dialog, dialog.FindControl<Button>("CloseWithoutWriteButton")!);
		await WaitUntilAsync(() => !_window.IsVisible);
	}

	[AvaloniaFact]
	public async Task ClickAndKeyDuringAHeldSend_ChangeNothing()
	{
		var fileMenu = _window.GetVisualDescendants().OfType<MenuItem>().First(item => item.IsVisible);
		ClickCenter(_window, fileMenu);
		Dispatcher.UIThread.RunJobs();
		fileMenu.IsSubMenuOpen.Should().BeTrue("the same click opens the menu when the window is not busy");
		fileMenu.Close();
		Dispatcher.UIThread.RunJobs();

		var send = new TaskCompletionSource<Result>();
		ArrangeNotInSync(_connected, _ => send.Task);
		_viewModel.RecipeGrid.UpdateSelection([0]);
		var screenRecipe = _fixture.Coordinator.CurrentRecipe;
		_window.Close();
		await WaitUntilAsync(() => _viewModel.IsBusy);

		ClickCenter(_window, fileMenu);
		_window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
		_window.KeyPressQwerty(PhysicalKey.N, RawInputModifiers.Control | RawInputModifiers.Shift);
		_window.Close();
		Dispatcher.UIThread.RunJobs();

		fileMenu.IsSubMenuOpen.Should().BeFalse();
		_fixture.Coordinator.CurrentRecipe.Should().BeSameAs(screenRecipe);
		_window.OwnedWindows.Should().BeEmpty();
		_fixture.PlcSyncService.SendNowCalls.Should().ContainSingle("a close during the send is refused");

		send.SetResult(Result.Ok());
		await WaitUntilAsync(() => !_window.IsVisible);
	}

	private void ArrangeNotInSync(PlcSessionSnapshot snapshot, Func<CancellationToken, Task<Result>>? send = null)
	{
		_fixture.PlcSyncService.SetSyncEnabled(true);
		_fixture.PlcSyncService.IsInSync = false;
		_fixture.PlcSyncService.PushPlcState(snapshot);
		if (send is not null)
		{
			_fixture.PlcSyncService.SendNow = send;
		}

		Dispatcher.UIThread.RunJobs();
	}

	private void AnswerExitDialog(PlcExitChoice choice)
	{
		_viewModel.PlcExit.ConfirmCloseInteraction.RegisterHandler(context =>
		{
			_exitDialogs.Add(context.Input);
			context.SetOutput(choice);
		});
	}

	private void ShouldHaveAsked(PlcExitReason reason, bool isIncomplete)
	{
		var dialog = _exitDialogs.Should().ContainSingle().Subject;
		dialog.Reason.Should().Be(reason);
		dialog.IsIncompleteWarningVisible.Should().Be(isIncomplete);
	}

	/// <summary>Closes the window and waits until the exit flow has ended.</summary>
	private async Task CloseAsync()
	{
		_window.Close();
		await WaitUntilAsync(() => !_window.IsVisible || _viewModel.AppFlows.IsIdle);
	}

	private async Task<PlcExitDialog> WaitForExitDialogAsync()
	{
		await WaitUntilAsync(() => _window.OwnedWindows.OfType<PlcExitDialog>().Any());
		return _window.OwnedWindows.OfType<PlcExitDialog>().Single();
	}

	private static void ClickCenter(TopLevel topLevel, Control control)
	{
		var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), topLevel)!.Value;
		topLevel.MouseDown(center, MouseButton.Left);
		topLevel.MouseUp(center, MouseButton.Left);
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

	public sealed record FailedSendCase(IError Error, bool IsLinkDropped, bool IsWriteStarted);
}
