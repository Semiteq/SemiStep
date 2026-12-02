using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;

using AwesomeAssertions;

using SemiStep.Tests.Core.Helpers;
using SemiStep.Tests.UI.Helpers;

using SemiStep.UI.RecipeGrid;
using SemiStep.UI.Styles;

using Xunit;

namespace SemiStep.Tests.UI.RecipeGrid;

/// <summary>View-level behaviors both grid views share; each derived fixture drives one view.</summary>
[Trait("Component", "UI")]
[Trait("Area", "RecipeGrid")]
[Trait("Category", "Integration")]
public abstract class RecipeGridViewContractTests : IAsyncLifetime
{
	public enum TextEntryGesture
	{
		F2,
		PrintableKey,
	}

	protected const string ActionColumnKey = "action";

	private const int SeededStepCount = 3;

	private readonly TextBox _outsideFocusTarget = new();
	private readonly DockPanel _viewPanel = new();

	protected UIFixture Fixture { get; } = new();

	protected IRecipeGridSurface Surface { get; private set; } = null!;

	protected Window Window { get; private set; } = null!;

	private protected IRecipeGridView View { get; private set; } = null!;

	private Control ViewControl => (Control)View;

	public async ValueTask InitializeAsync()
	{
		await Fixture.InitializeAsync();
		Fixture.SeedRecipe(SeededStepCount);

		Surface = CreateSurface(Fixture);
		Surface.Initialize();
		View = CreateView(Surface);

		DockPanel.SetDock(_outsideFocusTarget, Dock.Top);
		_viewPanel.Children.Add(_outsideFocusTarget);
		_viewPanel.Children.Add(ViewControl);
		Window = new Window { Width = 1600, Height = 800, Content = _viewPanel };
		// Production installs the palette at startup; without it the transposed cell borders are not hit-testable.
		CellPaletteInstaller.Install(Window.Resources, Fixture.AppConfiguration.GridStyle);

		Window.Show();
		Dispatcher.UIThread.RunJobs();
	}

	public async ValueTask DisposeAsync()
	{
		Window.Close();
		Surface.Dispose();
		await Fixture.DisposeAsync();
		GC.SuppressFinalize(this);
	}

	[AvaloniaFact]
	public void SelectionRequest_SelectsTheNativeItem()
	{
		Surface.RequestSelection(1);
		Dispatcher.UIThread.RunJobs();

		NativeSelectedStepIndices().Should().Equal(1);
	}

	[AvaloniaFact]
	public void SelectionRequest_WithNull_ClearsTheNativeSelection()
	{
		Surface.RequestSelection(1);
		Dispatcher.UIThread.RunJobs();

		Surface.RequestSelection(null);
		Dispatcher.UIThread.RunJobs();

		NativeSelectedStepIndices().Should().BeEmpty();
		Surface.SelectedStepIndices.Should().BeEmpty();
	}

	[AvaloniaFact]
	public void SelectionRequest_OutOfRange_LeavesTheNativeSelection()
	{
		Surface.RequestSelection(1);
		Dispatcher.UIThread.RunJobs();

		Surface.RequestSelection(99);
		Dispatcher.UIThread.RunJobs();

		NativeSelectedStepIndices().Should().Equal(1);
	}

	[AvaloniaFact]
	public void NativeMultiSelection_AddedInReverseOrder_ReachesTheSurfaceAscending()
	{
		AddToNativeSelection(2);
		Dispatcher.UIThread.RunJobs();
		AddToNativeSelection(0);
		Dispatcher.UIThread.RunJobs();

		Surface.SelectedStepIndices.Should().Equal(0, 2);
		Surface.SelectedStepIndex.Should().Be(0);
	}

	[AvaloniaFact]
	public void SyncSelectionFromSurface_AppliesTheSurfaceSelectionToTheNativeControl()
	{
		Surface.UpdateSelection([0, 2]);
		Dispatcher.UIThread.RunJobs();
		NativeSelectedStepIndices().Should().BeEmpty("precondition: the native selection is stale until the sync");

		View.SyncSelectionFromSurface();
		Dispatcher.UIThread.RunJobs();

		NativeSelectedStepIndices().Should().Equal(0, 2);
		Surface.SelectedStepIndices.Should().Equal(0, 2);
	}

	[AvaloniaTheory]
	[InlineData(false)]
	[InlineData(true)]
	public void ChangedCell_ClearsOnClickAway_AlsoDuringARun(bool runActive)
	{
		Fixture.SetRecipeActive(runActive);
		Dispatcher.UIThread.RunJobs();
		var row = RowAt(0);
		row.MarkChanged([RecipeTestDriver.StepDurationColumn]);
		Dispatcher.UIThread.RunJobs();

		PressCell(0, RecipeTestDriver.StepDurationColumn);
		row.IsChanged(RecipeTestDriver.StepDurationColumn).Should().BeTrue("the first press only arms the cell");

		PressCell(0, RecipeTestDriver.CommentColumn);
		row.IsChanged(RecipeTestDriver.StepDurationColumn).Should().BeFalse("a press on another cell clears it");
	}

	[AvaloniaFact]
	public void FocusGrid_MovesKeyboardFocusIntoTheGrid()
	{
		_outsideFocusTarget.Focus();
		Dispatcher.UIThread.RunJobs();
		ViewControl.IsKeyboardFocusWithin.Should().BeFalse("precondition: focus starts outside the grid");

		View.FocusGrid();
		Dispatcher.UIThread.RunJobs();

		ViewControl.IsKeyboardFocusWithin.Should().BeTrue();
	}

	[AvaloniaTheory]
	[InlineData(TextEntryGesture.F2)]
	[InlineData(TextEntryGesture.PrintableKey)]
	public void TextCell_EntersNoEditDuringARun_AndEntersEditAfterIt(TextEntryGesture gesture)
	{
		Fixture.SetRecipeActive(true);
		Dispatcher.UIThread.RunJobs();

		TryEnterTextEdit(gesture);
		View.IsEditing.Should().BeFalse("a run locks the cells");

		Fixture.SetRecipeActive(false);
		Dispatcher.UIThread.RunJobs();

		TryEnterTextEdit(gesture);
		View.IsEditing.Should().BeTrue("the same gesture enters edit once the run stops");
	}

	[AvaloniaFact]
	[Trait("Area", "ComboLock")]
	public void ComboCell_OpensNoListDuringARun_AndOpensAfterIt()
	{
		Fixture.SetRecipeActive(true);
		Dispatcher.UIThread.RunJobs();

		PressCell(1, ActionColumnKey);
		View.IsEditing.Should().BeFalse("a run locks the combo cells");
		HasOpenList().Should().BeFalse("a press on a locked combo cell opens no list");

		Fixture.SetRecipeActive(false);
		Dispatcher.UIThread.RunJobs();

		PressCell(2, ActionColumnKey);
		View.IsEditing.Should().BeTrue("after the run stops a press enters combo edit");
		HasOpenList().Should().BeTrue("after the run stops a press opens the list");
	}

	// The re-attach leg is the #221 class: the view's lock subscription must be rebuilt after the detach a flip causes.
	[AvaloniaTheory]
	[Trait("Area", "ComboLock")]
	[InlineData(false)]
	[InlineData(true)]
	public void RunStart_ClosesAnOpenList(bool viewReattached)
	{
		if (viewReattached)
		{
			ReattachView();
		}

		PressCell(1, ActionColumnKey);
		HasOpenList().Should().BeTrue("precondition: the press opens the list");

		Fixture.SetRecipeActive(true);
		Dispatcher.UIThread.RunJobs();

		HasOpenList().Should().BeFalse("a run start closes the open list");
		View.IsEditing.Should().BeFalse("a run start ends the combo edit");
	}

	protected abstract IRecipeGridSurface CreateSurface(UIFixture fixture);

	private protected abstract IRecipeGridView CreateView(IRecipeGridSurface surface);

	protected abstract RecipeRowViewModel RowAt(int stepIndex);

	protected abstract IReadOnlyList<int> NativeSelectedStepIndices();

	protected abstract void AddToNativeSelection(int stepIndex);

	/// <summary>The window point a press on the cell lands on.</summary>
	protected abstract Point CellPressPoint(int stepIndex, string columnKey);

	/// <summary>Makes the cell the keyboard target the way the operator does before typing.</summary>
	protected abstract void FocusCellForTyping(int stepIndex, string columnKey);

	private void PressCell(int stepIndex, string columnKey)
	{
		var point = CellPressPoint(stepIndex, columnKey);
		Window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
		Window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
		Dispatcher.UIThread.RunJobs();
	}

	private void TryEnterTextEdit(TextEntryGesture gesture)
	{
		FocusCellForTyping(0, RecipeTestDriver.CommentColumn);
		Dispatcher.UIThread.RunJobs();

		if (gesture == TextEntryGesture.F2)
		{
			Window.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
		}
		else
		{
			Window.TypeKey(PhysicalKey.Digit5, "5");
		}

		Dispatcher.UIThread.RunJobs();
	}

	private bool HasOpenList()
	{
		return ViewControl.GetVisualDescendants().OfType<ComboBox>().Any(comboBox => comboBox.IsDropDownOpen);
	}

	private void ReattachView()
	{
		_viewPanel.Children.Remove(ViewControl);
		Dispatcher.UIThread.RunJobs();
		_viewPanel.Children.Add(ViewControl);
		Dispatcher.UIThread.RunJobs();
	}
}
