using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace SemiStep.UI.Plc;

internal partial class PlcConflictDialog : Window
{
	private readonly PlcConflictDialogViewModel _viewModel;

	internal PlcConflictDialog(PlcConflictDialogViewModel viewModel)
	{
		InitializeComponent();
		_viewModel = viewModel;
		DataContext = viewModel;
	}

	public PlcConflictChoice Choice { get; private set; }

	protected override void OnOpened(EventArgs e)
	{
		base.OnOpened(e);
		_viewModel.Withdrawn += OnWithdrawn;
		if (_viewModel.IsWithdrawn)
		{
			OnWithdrawn();
		}
	}

	protected override void OnClosed(EventArgs e)
	{
		_viewModel.Withdrawn -= OnWithdrawn;
		base.OnClosed(e);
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

	private void OnWithdrawn()
	{
		CloseWith(PlcConflictChoice.LinkLost);
	}

	private void OnKeepLocalClick(object? sender, RoutedEventArgs e)
	{
		CloseWith(PlcConflictChoice.KeepLocal);
	}

	private void OnLoadFromPlcClick(object? sender, RoutedEventArgs e)
	{
		CloseWith(PlcConflictChoice.LoadFromPlc);
	}

	private void CloseWith(PlcConflictChoice choice)
	{
		Choice = choice;
		Close();
	}
}
