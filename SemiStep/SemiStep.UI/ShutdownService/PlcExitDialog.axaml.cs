using Avalonia.Controls;
using Avalonia.Interactivity;

namespace SemiStep.UI.ShutdownService;

/// <summary>Enter and Esc press Cancel, the safe default; the title bar X yields Cancel too.</summary>
internal partial class PlcExitDialog : Window
{
	internal PlcExitDialog(PlcExitDialogViewModel viewModel)
	{
		InitializeComponent();
		DataContext = viewModel;
	}

	protected override void OnOpened(EventArgs e)
	{
		base.OnOpened(e);
		CancelButton.Focus();
	}

	private void OnCloseWithoutWriteClick(object? sender, RoutedEventArgs e)
	{
		Close(PlcExitChoice.CloseWithoutWrite);
	}

	private void OnCancelClick(object? sender, RoutedEventArgs e)
	{
		Close(PlcExitChoice.Cancel);
	}
}
