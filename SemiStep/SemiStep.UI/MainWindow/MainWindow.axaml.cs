using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;

using ReactiveUI;
using ReactiveUI.Avalonia;

using SemiStep.UI.Localization;
using SemiStep.UI.Plc;
using SemiStep.UI.RecipeFile;
using SemiStep.UI.ShutdownService;
using SemiStep.UI.StyleEditor;

using LocalizationResources = SemiStep.UI.Localization.Resources;

namespace SemiStep.UI.MainWindow;

internal partial class MainWindow : ReactiveWindow<MainWindowViewModel>
{
	private bool _forceClose;

	public MainWindow()
	{
		InitializeComponent();

		Closing += OnWindowClosing;
		AddHandler(KeyDownEvent, OnBusyKeyDown, RoutingStrategies.Tunnel);

		this.WhenActivated(disposables =>
		{
			if (ViewModel is null)
			{
				return;
			}

			ViewModel.Clipboard.SetClipboard(Clipboard);

			ViewModel.RecipeFile.OpenFileInteraction
				.RegisterHandler(HandleOpenFileDialogAsync)
				.DisposeWith(disposables);

			ViewModel.RecipeFile.SaveFileInteraction
				.RegisterHandler(HandleSaveFileDialogAsync)
				.DisposeWith(disposables);

			ViewModel.RecipeFile.UnsavedChangesInteraction
				.RegisterHandler(HandleUnsavedChangesDialogAsync)
				.DisposeWith(disposables);

			ViewModel.ShowStyleEditorInteraction
				.RegisterHandler(HandleStyleEditorDialogAsync)
				.DisposeWith(disposables);

			ViewModel.ConflictFlow.ResolveConflictInteraction
				.RegisterHandler(HandleResolveConflictDialogAsync)
				.DisposeWith(disposables);

			ViewModel.RequestCloseInteraction
				.RegisterHandler(HandleRequestCloseAsync)
				.DisposeWith(disposables);

			ViewModel.PlcExit.ConfirmCloseInteraction
				.RegisterHandler(HandlePlcExitDialogAsync)
				.DisposeWith(disposables);

			var appFlows = ViewModel.AppFlows;
			appFlows.KeptCloseDue += OnKeptCloseDue;
			Disposable.Create(() => appFlows.KeptCloseDue -= OnKeptCloseDue)
				.DisposeWith(disposables);

			ViewModel.RecipeFile.NewRecipeCommand
				.Merge(ViewModel.RecipeFile.LoadRecipeCommand)
				.Merge(ViewModel.RecipeCommands.DeleteStepCommand)
				.Merge(ViewModel.Clipboard.CutStepCommand)
				.Subscribe(_ => RecipeGridHost.FocusActiveGrid())
				.DisposeWith(disposables);
		});
	}

	/// <summary>The busy look takes every key, so no grid key or menu gesture runs.</summary>
	private void OnBusyKeyDown(object? sender, KeyEventArgs e)
	{
		if (ViewModel is { IsBusy: true })
		{
			e.Handled = true;
		}
	}

	/// <summary>Runs the menu item a key no control took names; from a text box only Ctrl+Shift+T runs.</summary>
	protected override void OnKeyDown(KeyEventArgs e)
	{
		base.OnKeyDown(e);

		if (MenuBar.ItemFor(e) is not { InputGesture: { } gesture } item)
		{
			return;
		}

		// The orientation flip commits an open cell editor and changes only the view, so it stays
		// live while a text box has focus.
		var fromTextBox = e.Source is TextBox && !gesture.Equals(WindowGestures.ToggleOrientation);
		if (fromTextBox || (WindowGestures.BelongsToCellEditor(gesture) && IsEditingAt(e.Source)))
		{
			return;
		}

		if (item.Command is { } command && command.CanExecute(item.CommandParameter))
		{
			command.Execute(item.CommandParameter);
			e.Handled = true;
		}
	}

	// A canonical combo cell lives in CellTemplate, so its open list is not a DataGrid edit session.
	private bool IsEditingAt(object? source)
	{
		return RecipeGridHost.IsEditing
			|| (source as ILogical)?.GetSelfAndLogicalAncestors().OfType<ComboBox>().Any(combo => combo.IsDropDownOpen) == true;
	}

	private async void OnWindowClosing(object? sender, WindowClosingEventArgs e)
	{
		if (_forceClose)
		{
			return;
		}

		// The OS does not honor the cancellation on shutdown; a dialog would only
		// dangle while the process dies.
		if (e.CloseReason == WindowCloseReason.OSShutdown)
		{
			return;
		}

		if (ViewModel is not { } viewModel || HoldCloseForAppFlow(viewModel, e))
		{
			return;
		}

		var isDirty = viewModel.IsDirty;
		if (!viewModel.Exit.IsDue(isDirty))
		{
			return;
		}

		e.Cancel = true;

		await RunExitAsync(isDirty ? ShowUnsavedChangesDialogAsync : null);
	}

	/// <summary>
	/// While a dialog, a picker or the busy look is in front, a close request is ignored and that window comes forward.
	/// In a flow phase with nothing in front, the request is kept and runs the exit checks when the flow ends.
	/// </summary>
	private bool HoldCloseForAppFlow(MainWindowViewModel viewModel, WindowClosingEventArgs e)
	{
		if (viewModel.AppFlows.IsDialogShown || viewModel.IsBusy)
		{
			e.Cancel = true;
			ActivateTopmostWindow();

			return true;
		}

		if (!viewModel.AppFlows.IsIdle)
		{
			e.Cancel = true;
			viewModel.AppFlows.KeepCloseRequest();

			return true;
		}

		return false;
	}

	/// <summary>A native picker is not an app window; activating its owner brings it forward.</summary>
	private void ActivateTopmostWindow()
	{
		Window topmost = this;
		while (topmost.OwnedWindows.LastOrDefault(owned => owned.IsVisible) is { } owned)
		{
			topmost = owned;
		}

		topmost.Activate();
	}

	/// <summary>Nothing that waited for the app flows may act on a closed window.</summary>
	protected override void OnClosed(EventArgs e)
	{
		ViewModel?.AppFlows.ShutDown();
		base.OnClosed(e);
	}

	private void OnKeptCloseDue()
	{
		if (IsVisible)
		{
			Close();
		}
	}

	internal Task ShowExitChoiceAsync()
	{
		return RunExitAsync(ShowUnsavedChangesDialogAsync);
	}

	/// <summary>Reached from an async void handler, where a throw would kill the process; it is reported instead.</summary>
	private async Task RunExitAsync(Func<Task<UnsavedChangesChoice>>? askUnsavedChanges)
	{
		if (ViewModel is not { } viewModel)
		{
			return;
		}

		try
		{
			await viewModel.Exit.CloseOrKeepAsync(askUnsavedChanges, CloseWithoutChecks);
		}
		catch (Exception ex)
		{
			viewModel.ReportAndLog(new LocalizedText(nameof(LocalizationResources.ExitFailed)), ex);
		}
	}

	internal async Task HandleExitChoiceAsync(UnsavedChangesChoice result)
	{
		if (ViewModel is { } viewModel)
		{
			await viewModel.Exit.CloseOrKeepAfterAsync(result, CloseWithoutChecks);
		}
	}

	private void CloseWithoutChecks()
	{
		_forceClose = true;
		Close();
	}

	private Task<UnsavedChangesChoice> ShowUnsavedChangesDialogAsync()
	{
		return new ExitConfirmationDialog().ShowDialog<UnsavedChangesChoice>(this);
	}

	private async Task HandleUnsavedChangesDialogAsync(IInteractionContext<Unit, UnsavedChangesChoice> context)
	{
		context.SetOutput(await ShowUnsavedChangesDialogAsync());
	}

	private async Task HandleOpenFileDialogAsync(IInteractionContext<Unit, string?> context)
	{
		var files = await StorageProvider.OpenFilePickerAsync(RecipeFilePickerOptions.Open());
		context.SetOutput(files.Count > 0 ? files[0].Path.LocalPath : null);
	}

	private async Task HandleSaveFileDialogAsync(IInteractionContext<string?, string?> context)
	{
		var file = await StorageProvider.SaveFilePickerAsync(RecipeFilePickerOptions.Save(context.Input));
		context.SetOutput(file?.Path.LocalPath);
	}

	private async Task HandleStyleEditorDialogAsync(IInteractionContext<GridStyleEditorViewModel, Unit> context)
	{
		var window = new GridStyleEditorWindow { DataContext = context.Input };
		await window.ShowDialog(this);
		context.SetOutput(Unit.Default);
	}

	private async Task HandleResolveConflictDialogAsync(
		IInteractionContext<PlcConflictDialogViewModel, PlcConflictChoice> context)
	{
		var dialog = new PlcConflictDialog(context.Input);
		await dialog.ShowDialog(this);
		context.SetOutput(dialog.Choice);
	}

	private async Task HandlePlcExitDialogAsync(IInteractionContext<PlcExitDialogViewModel, PlcExitChoice> context)
	{
		context.SetOutput(await new PlcExitDialog(context.Input).ShowDialog<PlcExitChoice>(this));
	}

	private Task HandleRequestCloseAsync(IInteractionContext<Unit, Unit> context)
	{
		Close();
		context.SetOutput(Unit.Default);

		return Task.CompletedTask;
	}
}
