using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace SemiStep.UI.Plc;

internal partial class PlcConflictDialog : Window
{
	public bool KeepLocal { get; private set; }

	public bool Confirmed { get; private set; }

	internal PlcConflictDialog(PlcConflictDialogViewModel viewModel)
	{
		InitializeComponent();
		DataContext = viewModel;
	}

	/// <summary>Esc closes without a choice, as the title bar X and Alt+F4 do.</summary>
	protected override void OnKeyDown(KeyEventArgs e)
	{
		base.OnKeyDown(e);

		if (e.Key == Key.Escape && !e.Handled)
		{
			e.Handled = true;
			Close();
		}
	}

	private void OnKeepLocalClick(object? sender, RoutedEventArgs e)
	{
		KeepLocal = true;
		Confirmed = true;
		Close();
	}

	private void OnLoadFromPlcClick(object? sender, RoutedEventArgs e)
	{
		KeepLocal = false;
		Confirmed = true;
		Close();
	}
}
