using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;

using AwesomeAssertions;

using SemiStep.UI.Plc;

using Xunit;

namespace SemiStep.Tests.UI.Plc;

[Trait("Component", "UI")]
[Trait("Area", "PlcConflict")]
[Trait("Category", "Integration")]
public sealed class PlcConflictDialogTests
{
	[AvaloniaFact]
	public void Escape_ClosesTheDialogWithoutAChoice()
	{
		var owner = new Window();
		owner.Show();
		var dialog = new PlcConflictDialog(new PlcConflictDialogViewModel(localStepCount: 2, plcStepCount: 1));
		var shown = dialog.ShowDialog(owner);
		Dispatcher.UIThread.RunJobs();

		dialog.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
		Dispatcher.UIThread.RunJobs();

		shown.IsCompleted.Should().BeTrue("Esc closes the dialog");
		dialog.Choice.Should().Be(PlcConflictChoice.Closed, "closing without a choice is neither answer");
		owner.Close();
	}
}
