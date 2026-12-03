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
using SemiStep.UI.RecipeGrid.Transposed;

using Xunit;

namespace SemiStep.Tests.UI.RecipeGrid;

[Trait("Component", "UI")]
[Trait("Area", "RecipeGrid")]
[Trait("Category", "Integration")]
public sealed class RecipeGridHostTests : IAsyncLifetime
{
	private const int SeededStepCount = 3;
	private const string ActionColumnKey = "action";

	private readonly UIFixture _fixture = new();
	private ActiveRecipeGridSurface _router = null!;
	private Window? _window;

	public async ValueTask InitializeAsync()
	{
		await _fixture.InitializeAsync();
		_fixture.SeedRecipe(SeededStepCount);

		_router = _fixture.CreateActiveSurface();
		_router.Initialize();
	}

	public async ValueTask DisposeAsync()
	{
		_window?.Close();
		_router.CanonicalSurface.Dispose();
		_router.TransposedSurface.Dispose();
		await _fixture.DisposeAsync();
	}

	[AvaloniaFact]
	public void Host_WithRouterDataContext_RendersCanonicalViewWithRows()
	{
		var host = ShowHost();

		var canonicalView = host.GetVisualDescendants().OfType<CanonicalRecipeGridView>().SingleOrDefault();
		canonicalView.Should().NotBeNull("the host must render the canonical view as its content");

		var dataGrid = FindDataGrid(host);
		var dataGridRows = dataGrid.GetVisualDescendants().OfType<DataGridRow>().ToList();
		dataGridRows.Should().HaveCount(SeededStepCount);
	}

	[AvaloniaFact]
	public void Surface_ReturnsHostDataContext()
	{
		var host = ShowHost();

		host.Surface.Should().BeSameAs(_router);
	}

	[AvaloniaFact]
	public void ChildViews_ReceiveMatchingConcreteSurfaces_NotTheRouter()
	{
		var host = ShowHost();

		var canonicalView = (CanonicalRecipeGridView)host.Content!;
		canonicalView.DataContext.Should().BeSameAs(_router.CanonicalSurface);
		canonicalView.ViewModel.Should().BeSameAs(_router.CanonicalSurface);

		_router.ToggleOrientation();
		Dispatcher.UIThread.RunJobs();

		var transposedView = host.Content.Should().BeOfType<TransposedRecipeGridView>().Subject;
		transposedView.DataContext.Should().BeSameAs(_router.TransposedSurface);
		transposedView.ViewModel.Should().BeSameAs(_router.TransposedSurface);
	}

	[AvaloniaFact]
	public void ToggleOrientation_SwapsHostChild_BothWays()
	{
		var host = ShowHost();

		host.Content.Should().BeOfType<CanonicalRecipeGridView>();

		_router.ToggleOrientation();
		Dispatcher.UIThread.RunJobs();
		host.Content.Should().BeOfType<TransposedRecipeGridView>();

		_router.ToggleOrientation();
		Dispatcher.UIThread.RunJobs();
		host.Content.Should().BeOfType<CanonicalRecipeGridView>();
	}

	[AvaloniaFact]
	public void TransposedOrientation_RendersStepColumns_BuiltByTheFlip()
	{
		var host = ShowHost();

		_router.ToggleOrientation();
		Dispatcher.UIThread.RunJobs();

		_router.StepCount.Should().Be(SeededStepCount);
		var stepListBox = host.GetVisualDescendants().OfType<ListBox>().Single();
		stepListBox.ItemCount.Should().Be(SeededStepCount);
	}

	[AvaloniaFact]
	public void ToggleOrientation_SyncsVisualSelectionInIncomingView_BothWays()
	{
		var host = ShowHost();
		var dataGrid = FindDataGrid(host);
		dataGrid.SelectedIndex = 1;
		Dispatcher.UIThread.RunJobs();
		_router.SelectedStepIndices.Should().Equal(1);

		_router.ToggleOrientation();
		Dispatcher.UIThread.RunJobs();

		var stepListBox = host.GetVisualDescendants().OfType<ListBox>().Single();
		stepListBox.SelectedIndex.Should().Be(1, "the transposed view must show the carried-over selection");
		((ListBoxItem)stepListBox.ContainerFromIndex(1)!).IsSelected.Should().BeTrue();

		stepListBox.SelectedIndex = 2;
		Dispatcher.UIThread.RunJobs();
		_router.ToggleOrientation();
		Dispatcher.UIThread.RunJobs();

		_router.SelectedStepIndices.Should().Equal(2);
		dataGrid.SelectedItems.Cast<object>().Should().ContainSingle()
			.Which.Should().BeSameAs(
				_router.CanonicalSurface.RecipeRows[2],
				"the canonical view must show the selection made while transposed was active");
	}

	[AvaloniaFact]
	public void IsEditing_TransposedArm_TracksEditorFocus_ThroughHostForwarding()
	{
		var host = ShowHost();
		_router.ToggleOrientation();
		Dispatcher.UIThread.RunJobs();

		host.IsEditing.Should().BeFalse();

		// Property-text cells are lazy: focus the display presenter and press F2 so the coordinator builds
		// and focuses the editor. Host IsEditing forwards the view's coordinator-driven active-edit state.
		var stepListBox = host.GetVisualDescendants().OfType<ListBox>().Single();
		var presenter = stepListBox.GetVisualDescendants().OfType<TransposedTextCellPresenter>().First(candidate =>
			candidate.DataContext is ParameterCellViewModel cell
			&& cell.Descriptor.ParameterKey == RecipeTestDriver.StepDurationColumn
			&& candidate.IsEnabled);
		presenter.Focus();
		_window!.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
		Dispatcher.UIThread.RunJobs();

		host.IsEditing.Should().BeTrue();
	}

	[AvaloniaFact]
	public void NonRouterDataContext_ClearsContentAndChildDataContexts()
	{
		var host = ShowHost();
		host.Content.Should().NotBeNull();

		host.DataContext = new object();
		Dispatcher.UIThread.RunJobs();

		host.Content.Should().BeNull();
		host.IsEditing.Should().BeFalse();
	}

	[AvaloniaFact]
	public void SelectionRequest_OnSurface_SelectsRowInHostedView()
	{
		var host = ShowHost();

		_router.RequestSelection(1);
		Dispatcher.UIThread.RunJobs();

		var dataGrid = FindDataGrid(host);
		dataGrid.SelectedIndex.Should().Be(1);
	}

	[AvaloniaFact]
	public void IsEditing_TracksCellEditorLifecycle_ThroughHostForwarding()
	{
		var host = ShowHost();
		var dataGrid = FindDataGrid(host);

		host.IsEditing.Should().BeFalse();

		var durationColumn = dataGrid.Columns.Single(column =>
			(column.Tag as string) == RecipeTestDriver.StepDurationColumn);
		DataGridTestHelper.SetCurrentCell(dataGrid, rowIndex: 0, durationColumn);
		dataGrid.BeginEdit();
		Dispatcher.UIThread.RunJobs();

		host.IsEditing.Should().BeTrue();

		dataGrid.CancelEdit();
		Dispatcher.UIThread.RunJobs();

		host.IsEditing.Should().BeFalse();
	}

	[AvaloniaTheory]
	[Trait("Area", "ComboOpen")]
	[InlineData(0)]
	[InlineData(2)]
	public void Lock_ClosesCanonicalListOpenedByPress_AfterOrientationFlips(int flipCount)
	{
		var host = ShowHost();
		FlipOrientation(flipCount);
		var presenter = CanonicalActionCell(FindDataGrid(host), 1);
		var actionIdBefore = _fixture.Coordinator.CurrentRecipe.Steps[1].ActionKey;
		Click(presenter);
		var comboBox = (ComboBox)presenter.Editor!;
		comboBox.IsDropDownOpen.Should().BeTrue("precondition: the press opens the list");
		_window!.FocusManager.GetFocusedElement().Should().BeOfType<ComboBoxItem>(
			"precondition: the open list holds keyboard focus");

		_fixture.SetRecipeActive(true);
		Dispatcher.UIThread.RunJobs();

		comboBox.IsDropDownOpen.Should().BeFalse("the lock closes the open list after any number of flips");
		var window = _window!;
		window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
		window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
		Dispatcher.UIThread.RunJobs();
		_fixture.Coordinator.CurrentRecipe.Steps[1].ActionKey.Should().Be(actionIdBefore);
		presenter.IsEditing.Should().BeFalse("the lock ends the edit, so the cell shows the recipe value as text");
	}

	[AvaloniaTheory]
	[Trait("Area", "ComboOpen")]
	[InlineData(1)]
	[InlineData(3)]
	public void Lock_ClosesTransposedListOpenedByPress_AfterOrientationFlips(int flipCount)
	{
		var host = ShowHost();
		FlipOrientation(flipCount);
		var stepListBox = host.GetVisualDescendants().OfType<ListBox>().Single();
		Click(TransposedActionCell(stepListBox, 1));
		var comboBox = stepListBox.GetVisualDescendants().OfType<ComboBox>().Single();
		comboBox.IsDropDownOpen.Should().BeTrue("precondition: the press opens the list");

		_fixture.SetRecipeActive(true);
		Dispatcher.UIThread.RunJobs();

		comboBox.IsDropDownOpen.Should().BeFalse("the lock closes the open list after any number of flips");
	}

	[AvaloniaTheory]
	[Trait("Area", "ComboOpen")]
	[InlineData(0)]
	[InlineData(1)]
	public void FlipWithAComboListDroppedDown_ClosesItAndKeepsTheCommittedValue(int flipCount)
	{
		var host = ShowHost();
		FlipOrientation(flipCount);
		_fixture.Coordinator.ChangeStepAction(1, RecipeTestDriver.ForLoopActionId).IsSuccess.Should().BeTrue();
		Dispatcher.UIThread.RunJobs();
		var comboBox = OpenActionList(host, stepIndex: 1);

		_router.ToggleOrientation();
		Dispatcher.UIThread.RunJobs();

		comboBox.IsDropDownOpen.Should().BeFalse("the flip closes the open list");
		_fixture.Coordinator.CurrentRecipe.Steps[1].ActionKey.Should().Be(RecipeTestDriver.ForLoopActionId);
		var incomingRow = flipCount == 0
			? _router.TransposedSurface.StepColumns[1].Row
			: _router.CanonicalSurface.RecipeRows[1];
		incomingRow.CurrentStep.ActionKey.Should().Be(RecipeTestDriver.ForLoopActionId);
		_fixture.MessagePanel.Entries.Should().NotContain(entry => entry.IsError);
		host.IsEditing.Should().BeFalse();
	}

	[AvaloniaFact]
	public void ContextMenu_OnWrappingPanel_OpensOnRightClickOverGridRow()
	{
		var contextMenu = new ContextMenu { Items = { new MenuItem { Header = "Add step" } } };
		var host = ShowHost(panel => panel.ContextMenu = contextMenu);
		var dataGrid = FindDataGrid(host);

		var window = _window!;
		var row = dataGrid.GetVisualDescendants().OfType<DataGridRow>().First();
		var center = row.TranslatePoint(
			new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window);
		center.Should().NotBeNull();

		window.MouseDown(center!.Value, MouseButton.Right);
		window.MouseUp(center.Value, MouseButton.Right);
		Dispatcher.UIThread.RunJobs();

		contextMenu.IsOpen.Should().BeTrue(
			"a right-click over grid rows must bubble to the wrapping panel's context menu");
	}

	private RecipeGridHost ShowHost(Action<Panel>? configurePanel = null)
	{
		var host = new RecipeGridHost { DataContext = _router };
		var panel = new Panel { Children = { host } };
		configurePanel?.Invoke(panel);

		_window = new Window
		{
			Width = 1200,
			Height = 600,
			Content = panel,
		};

		_window.Show();
		Dispatcher.UIThread.RunJobs();

		return host;
	}

	private static DataGrid FindDataGrid(RecipeGridHost host)
	{
		var dataGrid = host.GetVisualDescendants().OfType<DataGrid>().SingleOrDefault();
		dataGrid.Should().NotBeNull();

		return dataGrid;
	}

	private void FlipOrientation(int flipCount)
	{
		for (var i = 0; i < flipCount; i++)
		{
			_router.ToggleOrientation();
			Dispatcher.UIThread.RunJobs();
		}
	}

	private LazyComboCellPresenter CanonicalActionCell(DataGrid dataGrid, int rowIndex)
	{
		var column = dataGrid.Columns.Single(c => Equals(c.Tag, ActionColumnKey));

		return (LazyComboCellPresenter)column.GetCellContent(_router.CanonicalSurface.RecipeRows[rowIndex]);
	}

	private ComboBox OpenActionList(RecipeGridHost host, int stepIndex)
	{
		ComboBox comboBox;
		if (host.Content is TransposedRecipeGridView)
		{
			var stepListBox = host.GetVisualDescendants().OfType<ListBox>().Single();
			Click(TransposedActionCell(stepListBox, stepIndex));
			comboBox = stepListBox.GetVisualDescendants().OfType<ComboBox>().Single();
		}
		else
		{
			var presenter = CanonicalActionCell(FindDataGrid(host), stepIndex);
			Click(presenter);
			comboBox = (ComboBox)presenter.Editor!;
		}

		comboBox.IsDropDownOpen.Should().BeTrue("precondition: the press opens the list");
		return comboBox;
	}

	private static Border TransposedActionCell(ListBox stepListBox, int columnIndex)
	{
		var container = (ListBoxItem)stepListBox.ContainerFromIndex(columnIndex)!;

		return container.GetVisualDescendants()
			.OfType<Border>()
			.Single(border => border.Classes.Contains("transposed-cell")
				&& border.DataContext is ParameterCellViewModel cell
				&& cell.Descriptor.ParameterKey == ActionColumnKey);
	}

	private void Click(Control control)
	{
		var window = _window!;
		var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
		center.Should().NotBeNull();

		window.MouseDown(center!.Value, MouseButton.Left);
		window.MouseUp(center.Value, MouseButton.Left);
		Dispatcher.UIThread.RunJobs();
	}
}
