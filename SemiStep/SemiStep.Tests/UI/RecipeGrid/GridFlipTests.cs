using System.Reactive.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;

using AwesomeAssertions;

using SemiStep.Core.Configuration;
using SemiStep.Core.Plc.State;
using SemiStep.Tests.Core.Helpers;
using SemiStep.Tests.Helpers;
using SemiStep.Tests.UI.Helpers;

using SemiStep.UI.MainWindow;
using SemiStep.UI.RecipeGrid;
using SemiStep.UI.RecipeGrid.Transposed;

using Xunit;

namespace SemiStep.Tests.UI.RecipeGrid;

// One live surface: only the shown orientation holds rows, and a flip rebuilds the incoming one from the session.
[Trait("Component", "UI")]
[Trait("Area", "RecipeGrid")]
[Trait("Category", "Integration")]
public sealed class GridFlipTests : IAsyncLifetime
{
	private const int StepCount = 6;
	private const string ValidDuration = "00:00:45";
	private const float ValidDurationSeconds = 45f;
	private const string OutOfRangeDuration = "100000";

	private readonly UIFixture _fixture = new();
	private MainWindowViewModel _viewModel = null!;
	private ActiveRecipeGridSurface _grid = null!;
	private Window? _window;

	public async ValueTask InitializeAsync()
	{
		await _fixture.InitializeAsync();
		_fixture.SetSyncEnabled(true);
		_fixture.SeedRecipe(StepCount);
		_viewModel = _fixture.CreateMainWindowViewModel();
		_grid = (ActiveRecipeGridSurface)_viewModel.RecipeGrid;
		_grid.Initialize();
	}

	public async ValueTask DisposeAsync()
	{
		_window?.Close();
		_viewModel.Dispose();
		await _fixture.DisposeAsync();
	}

	[AvaloniaTheory]
	[InlineData(GridOrientation.RowsAsSteps)]
	[InlineData(GridOrientation.ColumnsAsSteps)]
	public void Startup_OnlyTheConfiguredOrientationHoldsRows(GridOrientation orientation)
	{
		var router = _fixture.CreateActiveSurface(
			_fixture.AppConfiguration.GridStyle with { Orientation = orientation });

		router.Initialize();

		SurfaceOf(router, orientation).StepCount.Should().Be(StepCount);
		SurfaceOf(router, Other(orientation)).StepCount.Should().Be(0, "the surface not shown builds no rows");
	}

	[AvaloniaFact]
	public void InactiveSurface_HoldsNoRows_ThroughEditsAndARun()
	{
		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId).IsSuccess.Should().BeTrue();
		Run(0, 1);

		_grid.TransposedSurface.StepColumns.Should().BeEmpty();
		_grid.CanonicalSurface.RecipeRows.Should().HaveCount(StepCount + 1);
		_grid.CanonicalSurface.RecipeRows[1].IsCurrentStep.Should().BeTrue();

		_grid.ToggleOrientation();

		_grid.CanonicalSurface.RecipeRows.Should().BeEmpty("the outgoing surface releases its rows");
		_grid.TransposedSurface.StepColumns.Should().HaveCount(StepCount + 1);
	}

	[AvaloniaTheory]
	[InlineData(false)]
	[InlineData(true)]
	public void FlipWithoutRun_CarriesTheSelectionAndTheMarks(bool startTransposed)
	{
		StartIn(startTransposed);
		_fixture.Coordinator.ChangeStepAction(0, RecipeTestDriver.ForLoopActionId).IsSuccess.Should().BeTrue();
		_grid.UpdateSelection([1, 2]);

		_grid.ToggleOrientation();

		_grid.SelectedStepIndices.Should().Equal(1, 2);
		ActiveRow(0).ChangedColumns.Should().BeEquivalentTo([RecipeTestDriver.TaskColumn]);
		_grid.StepCount.Should().Be(StepCount);
	}

	[AvaloniaTheory]
	[InlineData(false)]
	[InlineData(true)]
	public void ClickAwayClearThenFlip_ShowsNoMarkOnThatCell(bool startTransposed)
	{
		StartIn(startTransposed);
		_fixture.Coordinator.ChangeStepAction(0, RecipeTestDriver.ForLoopActionId).IsSuccess.Should().BeTrue();
		ActiveRow(0).IsChanged(RecipeTestDriver.TaskColumn).Should().BeTrue("precondition");
		if (startTransposed)
		{
			_grid.TransposedSurface.ClearChangedByClickAway(ActiveRow(0), RecipeTestDriver.TaskColumn);
		}
		else
		{
			_grid.CanonicalSurface.ClearChangedByClickAway(ActiveRow(0), RecipeTestDriver.TaskColumn);
		}

		_grid.ToggleOrientation();

		ActiveRow(0).IsChanged(RecipeTestDriver.TaskColumn).Should().BeFalse();
	}

	[AvaloniaTheory]
	[InlineData(false)]
	[InlineData(true)]
	public void FlipDuringRun_PaintsTheRunningStepAndKeepsTheGridReadOnly(bool startTransposed)
	{
		StartIn(startTransposed);
		Run(0, 1, 2);
		_grid.IsReadOnly.Should().BeTrue("precondition: a run locks the grid");

		_grid.ToggleOrientation();

		RowStates().Should().Equal("past", "past", "running", "idle", "idle", "idle");
		_grid.IsReadOnly.Should().BeTrue();
	}

	[AvaloniaTheory]
	[InlineData(false)]
	[InlineData(true)]
	public void FlipAfterStop_KeepsTheStopMarkerAndThePastTints(bool startTransposed)
	{
		StartIn(startTransposed);
		Run(0, 1, 2);
		Stop();
		var statesBefore = RowStates();
		statesBefore.Should().Equal("past", "past", "stop", "idle", "idle", "idle");

		_grid.ToggleOrientation();

		RowStates().Should().Equal(statesBefore);
		_grid.IsReadOnly.Should().BeFalse();
	}

	[AvaloniaTheory]
	[InlineData(false)]
	[InlineData(true)]
	public void FlipWithAnEmptyRecipe_ShowsTheEmptyHint(bool startTransposed)
	{
		StartIn(startTransposed);
		_fixture.Coordinator.NewRecipe();
		_grid.IsRecipeEmpty.Should().BeTrue("precondition");

		_grid.ToggleOrientation();

		_grid.IsRecipeEmpty.Should().BeTrue();
		_grid.StepCount.Should().Be(0);
	}

	[AvaloniaTheory]
	[InlineData(false)]
	[InlineData(true)]
	public void FlipWithAnOpenEditor_ValidValue_CommitsBeforeTheFlip(bool startTransposed)
	{
		var host = ShowHost(startTransposed);
		var recipeBefore = _fixture.Coordinator.CurrentRecipe;
		var editor = OpenDurationEditor(host, stepIndex: 0);
		editor.Text = ValidDuration;

		// No dispatcher turn between: the commit must land before the outgoing rows are released.
		_grid.ToggleOrientation();

		_fixture.Coordinator.CurrentRecipe.Should().NotBeSameAs(recipeBefore, "the edit reached the session");
		ActiveRow(0).GetPropertyValue(RecipeTestDriver.StepDurationColumn).Should().Be(ValidDurationSeconds);
		ActiveRow(0).IsChanged(RecipeTestDriver.StepDurationColumn)
			.Should().BeFalse("an operator edit is no change mark");
		_fixture.MessagePanel.Entries.Should().NotContain(entry => entry.IsError);
		Dispatcher.UIThread.RunJobs();
		host.IsEditing.Should().BeFalse();
	}

	[AvaloniaTheory]
	[InlineData(false)]
	[InlineData(true)]
	public void FlipWithAnOpenEditor_RejectedValue_ReportsKeepsTheOldValueAndFlips(bool startTransposed)
	{
		var host = ShowHost(startTransposed);
		var recipeBefore = _fixture.Coordinator.CurrentRecipe;
		var valueBefore = ActiveRow(0).GetPropertyValue(RecipeTestDriver.StepDurationColumn);
		var editor = OpenDurationEditor(host, stepIndex: 0);
		editor.Text = OutOfRangeDuration;

		_grid.ToggleOrientation();
		Dispatcher.UIThread.RunJobs();

		_fixture.MessagePanel.Entries.Should().Contain(entry => entry.IsError, "the rejection is reported");
		_fixture.Coordinator.CurrentRecipe.Should().BeSameAs(recipeBefore);
		ActiveRow(0).GetPropertyValue(RecipeTestDriver.StepDurationColumn).Should().Be(valueBefore);
		_grid.Orientation.Should().Be(startTransposed ? GridOrientation.RowsAsSteps : GridOrientation.ColumnsAsSteps);
		host.Content.Should().BeAssignableTo(
			startTransposed ? typeof(CanonicalRecipeGridView) : typeof(TransposedRecipeGridView));
	}

	[AvaloniaFact]
	public void FirstFlipToCanonical_ShowsTheCarriedSelection()
	{
		var host = ShowHost(startTransposed: true);
		var stepListBox = host.GetVisualDescendants().OfType<TransposedStepListBox>().Single();
		ClickTransposedCell(stepListBox, 1, RawInputModifiers.None);

		_grid.ToggleOrientation();
		Dispatcher.UIThread.RunJobs();

		_grid.SelectedStepIndices.Should().Equal(1);
		FindDataGrid(host).SelectedItems.Cast<object>().Should().Equal(_grid.CanonicalSurface.RecipeRows[1]);
	}

	[AvaloniaFact]
	public void FlipToCanonical_ScrollsTheCarriedSelectionIntoView()
	{
		_fixture.SeedRecipe(200);
		var host = ShowHost(startTransposed: true);
		_grid.UpdateSelection([150]);

		_grid.ToggleOrientation();
		Dispatcher.UIThread.RunJobs();

		var dataGrid = host.GetVisualDescendants().OfType<DataGrid>().Single();
		dataGrid.GetVisualDescendants().OfType<DataGridRow>()
			.Should().Contain(row => row.IsVisible && row.DataContext == _grid.CanonicalSurface.RecipeRows[150]);
	}

	[AvaloniaTheory]
	[InlineData(false)]
	[InlineData(true)]
	public void DeleteAfterAFlip_RemovesTheCarriedSelection(bool startTransposed)
	{
		StartIn(startTransposed);
		_grid.UpdateSelection([1, 3]);
		var kept = new[] { 0, 2, 4, 5 }.Select(i => _fixture.Coordinator.CurrentRecipe.Steps[i]).ToList();

		_grid.ToggleOrientation();
		_viewModel.RecipeCommands.DeleteStepCommand.Execute().Subscribe();

		_fixture.Coordinator.CurrentRecipe.Steps.Should().Equal(kept);
		_grid.StepCount.Should().Be(kept.Count);
	}

	[AvaloniaTheory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task CopyAfterAFlip_CopiesTheCarriedSelection(bool startTransposed)
	{
		ShowHost(startTransposed);
		var clipboard = _window!.Clipboard!;
		_viewModel.Clipboard.SetClipboard(clipboard);
		_fixture.Coordinator.UpdateStepProperty(3, RecipeTestDriver.CommentColumn, "third")
			.IsSuccess.Should().BeTrue();
		_grid.UpdateSelection([1, 3]);
		await _viewModel.Clipboard.CopyStepCommand.Execute();
		var copiedBeforeFlip = await clipboard.TryGetTextAsync();
		await clipboard.SetTextAsync(string.Empty);

		_grid.ToggleOrientation();
		await _viewModel.Clipboard.CopyStepCommand.Execute();

		copiedBeforeFlip.Should().Contain("third");
		(await clipboard.TryGetTextAsync()).Should().Be(copiedBeforeFlip);
	}

	[AvaloniaFact]
	public void ShiftClickAfterAFlipToTransposed_AnchorsOnTheCarriedSelection()
	{
		var host = ShowHost(startTransposed: false);
		FindDataGrid(host).SelectedIndex = 1;
		Dispatcher.UIThread.RunJobs();

		_grid.ToggleOrientation();
		Dispatcher.UIThread.RunJobs();
		var stepListBox = host.GetVisualDescendants().OfType<TransposedStepListBox>().Single();
		ClickTransposedCell(stepListBox, 3, RawInputModifiers.Shift);

		_grid.SelectedStepIndices.Should().Equal(1, 2, 3);
	}

	[AvaloniaFact]
	public void ShiftClickAfterAFlipToCanonical_AnchorsOnTheCarriedSelection()
	{
		var host = ShowHost(startTransposed: true);
		var stepListBox = host.GetVisualDescendants().OfType<TransposedStepListBox>().Single();
		ClickTransposedCell(stepListBox, 1, RawInputModifiers.None);
		_grid.SelectedStepIndices.Should().Equal(1);

		_grid.ToggleOrientation();
		Dispatcher.UIThread.RunJobs();
		ClickCanonicalCell(FindDataGrid(host), 3, RawInputModifiers.Shift);

		_grid.SelectedStepIndices.Should().Equal(1, 2, 3);
	}

	[AvaloniaFact]
	public void RepeatedFlips_LeaveOneSubscriberOnEditsAndNoneOnTheInactiveRun()
	{
		var canonicalLogger = new RecordingLogger<CanonicalRecipeGridSurface>();
		var transposedLogger = new RecordingLogger<TransposedRecipeGridSurface>();
		var router = _fixture.ConnectSurfaces(
			_fixture.CreateCanonicalSurface(canonicalLogger),
			_fixture.CreateTransposedSurface(transposedLogger));
		router.Initialize();
		for (var i = 0; i < 7; i++)
		{
			router.ToggleOrientation();
		}

		router.Orientation.Should().Be(GridOrientation.ColumnsAsSteps);
		var inactiveScrollRequests = new List<int>();
		using var subscription = router.CanonicalSurface.RunningStepScrollRequests
			.Subscribe(inactiveScrollRequests.Add);
		var mutationLogsBefore = MutationLogCount(canonicalLogger) + MutationLogCount(transposedLogger);

		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId).IsSuccess.Should().BeTrue();
		Run(0, 1, 2);

		(MutationLogCount(canonicalLogger) + MutationLogCount(transposedLogger) - mutationLogsBefore)
			.Should().Be(1, "only the active surface follows edits, once, after seven flips");
		router.CanonicalSurface.StepCount.Should().Be(0);
		inactiveScrollRequests.Should().BeEmpty("the inactive surface does not follow the run");
		router.TransposedSurface.StepColumns[2].Row.IsCurrentStep.Should().BeTrue();
	}

	private static int MutationLogCount<T>(RecordingLogger<T> logger)
	{
		return logger.Snapshot()
			.Count(entry => entry.Message.StartsWith("Mutation signal received", StringComparison.Ordinal));
	}

	private static GridOrientation Other(GridOrientation orientation)
	{
		return orientation == GridOrientation.ColumnsAsSteps
			? GridOrientation.RowsAsSteps
			: GridOrientation.ColumnsAsSteps;
	}

	private static IRecipeGridSurface SurfaceOf(ActiveRecipeGridSurface router, GridOrientation orientation)
	{
		return orientation == GridOrientation.ColumnsAsSteps ? router.TransposedSurface : router.CanonicalSurface;
	}

	private void StartIn(bool transposed)
	{
		if (transposed)
		{
			_grid.ToggleOrientation();
		}

		_grid.Orientation.Should().Be(transposed ? GridOrientation.ColumnsAsSteps : GridOrientation.RowsAsSteps);
	}

	private RecipeRowViewModel ActiveRow(int stepIndex)
	{
		return _grid.Orientation == GridOrientation.ColumnsAsSteps
			? _grid.TransposedSurface.StepColumns[stepIndex].Row
			: _grid.CanonicalSurface.RecipeRows[stepIndex];
	}

	private List<string> RowStates()
	{
		return [.. Enumerable.Range(0, _grid.StepCount).Select(i => ActiveRow(i) switch
		{
			{ IsCurrentStep: true } => "running",
			{ IsStopStep: true } => "stop",
			{ IsPastStep: true } => "past",
			_ => "idle",
		})];
	}

	private void Run(params int[] lines)
	{
		foreach (var line in lines)
		{
			_fixture.S7Service.PushExecutionState(
				PlcExecutionInfo.Empty with { RecipeActive = true, ActualLine = line });
			Dispatcher.UIThread.RunJobs();
		}
	}

	private void Stop()
	{
		_fixture.S7Service.PushExecutionState(PlcExecutionInfo.Empty);
		Dispatcher.UIThread.RunJobs();
	}

	private RecipeGridHost ShowHost(bool startTransposed)
	{
		StartIn(startTransposed);
		var host = new RecipeGridHost { DataContext = _grid };
		_window = new Window { Width = 1200, Height = 600, Content = host };
		_window.Show();
		Dispatcher.UIThread.RunJobs();

		return host;
	}

	private TextBox OpenDurationEditor(RecipeGridHost host, int stepIndex)
	{
		if (_grid.Orientation == GridOrientation.ColumnsAsSteps)
		{
			var stepListBox = host.GetVisualDescendants().OfType<TransposedStepListBox>().Single();
			var container = (ListBoxItem)stepListBox.ContainerFromIndex(stepIndex)!;
			container.GetVisualDescendants().OfType<TransposedTextCellPresenter>()
				.Single(presenter => IsDurationCell(presenter.DataContext))
				.Focus();
			_window!.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
			Dispatcher.UIThread.RunJobs();
			host.IsEditing.Should().BeTrue("precondition: the editor is open");

			return container.GetVisualDescendants()
				.OfType<TextBox>()
				.Single(textBox => IsDurationCell(textBox.DataContext));
		}

		var dataGrid = FindDataGrid(host);
		var column = dataGrid.Columns
			.Single(candidate => (candidate.Tag as string) == RecipeTestDriver.StepDurationColumn);
		DataGridTestHelper.SetCurrentCell(dataGrid, stepIndex, column);
		dataGrid.BeginEdit();
		Dispatcher.UIThread.RunJobs();
		host.IsEditing.Should().BeTrue("precondition: the editor is open");

		return dataGrid.GetVisualDescendants().OfType<TextBox>().Single(textBox => textBox.IsVisible);
	}

	private static bool IsDurationCell(object? dataContext)
	{
		return dataContext is ParameterCellViewModel cell
			&& cell.Descriptor.ParameterKey == RecipeTestDriver.StepDurationColumn;
	}

	private static DataGrid FindDataGrid(RecipeGridHost host)
	{
		return host.GetVisualDescendants().OfType<DataGrid>().Single();
	}

	private void ClickTransposedCell(TransposedStepListBox stepListBox, int columnIndex, RawInputModifiers modifiers)
	{
		var container = (ListBoxItem)stepListBox.ContainerFromIndex(columnIndex)!;
		var border = container.GetVisualDescendants()
			.OfType<Border>()
			.Single(candidate => candidate.Classes.Contains("transposed-cell")
				&& IsDurationCell(candidate.DataContext));
		Click(border, modifiers);
	}

	private void ClickCanonicalCell(DataGrid dataGrid, int rowIndex, RawInputModifiers modifiers)
	{
		var column = dataGrid.Columns
			.Single(candidate => (candidate.Tag as string) == RecipeTestDriver.CommentColumn);
		var cell = column.GetCellContent(_grid.CanonicalSurface.RecipeRows[rowIndex])!
			.FindAncestorOfType<DataGridCell>()!;
		Click(cell, modifiers);
	}

	private void Click(Control control, RawInputModifiers modifiers)
	{
		var point = control.TranslatePoint(new Point(3, 3), _window!);
		point.Should().NotBeNull();
		_window!.MouseDown(point!.Value, MouseButton.Left, modifiers);
		_window!.MouseUp(point.Value, MouseButton.Left, modifiers);
		Dispatcher.UIThread.RunJobs();
	}
}
