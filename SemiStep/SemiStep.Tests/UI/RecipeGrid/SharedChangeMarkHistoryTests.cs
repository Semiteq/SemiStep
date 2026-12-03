using System.Windows.Input;

using Avalonia.Headless.XUnit;

using AwesomeAssertions;

using SemiStep.Core.Configuration;
using SemiStep.Core.Recipes;
using SemiStep.Tests.Core.Helpers;
using SemiStep.Tests.UI.Helpers;
using SemiStep.UI.Coordinator;
using SemiStep.UI.MainWindow;
using SemiStep.UI.RecipeGrid;

using Xunit;

namespace SemiStep.Tests.UI.RecipeGrid;

[Trait("Component", "UI")]
[Trait("Area", "ChangeHighlight")]
[Trait("Category", "Integration")]
public sealed class SharedChangeMarkHistoryTests : IAsyncLifetime
{
	private const string OtherTaskValue = "5";

	private readonly UIFixture _fixture = new();
	private MainWindowViewModel _viewModel = null!;
	private ActiveRecipeGridSurface _grid = null!;

	public async ValueTask InitializeAsync()
	{
		await _fixture.InitializeAsync();
		_viewModel = _fixture.CreateMainWindowViewModel();
		_grid = (ActiveRecipeGridSurface)_viewModel.RecipeGrid;
		_fixture.SeedRecipe(3);
		_grid.Initialize();
	}

	public ValueTask DisposeAsync()
	{
		_viewModel.Dispose();
		return _fixture.DisposeAsync();
	}

	private ICommand ClearCommand => _viewModel.RecipeCommands.ClearChangeMarksCommand;

	private Recipe CurrentRecipe => _fixture.Coordinator.CurrentRecipe;

	[AvaloniaTheory]
	[InlineData(false)]
	[InlineData(true)]
	public void EditThenFlip_ShowsNoMarkOnTheEditedCell(bool startTransposed)
	{
		StartIn(startTransposed);
		ChangeAction(0, RecipeTestDriver.ForLoopActionId);

		EditCell(ActiveRow(0), RecipeTestDriver.TaskColumn, OtherTaskValue);
		_grid.ToggleOrientation();

		ShouldHaveMarks(0);
	}

	[AvaloniaTheory]
	[InlineData(false)]
	[InlineData(true)]
	public void EditUndoRedoAcrossFlips_MarksMatchTheHistory(bool startTransposed)
	{
		StartIn(startTransposed);
		ChangeAction(0, RecipeTestDriver.ForLoopActionId);
		ChangeAction(1, RecipeTestDriver.ForLoopActionId);
		EditCell(ActiveRow(0), RecipeTestDriver.TaskColumn, OtherTaskValue);

		_grid.ToggleOrientation();
		_fixture.Coordinator.Undo().IsSuccess.Should().BeTrue();

		ShouldHaveMarks(0, RecipeTestDriver.TaskColumn);
		ShouldHaveMarks(1, RecipeTestDriver.TaskColumn);

		_grid.ToggleOrientation();
		_fixture.Coordinator.Undo().IsSuccess.Should().BeTrue();

		ShouldHaveMarks(0, RecipeTestDriver.TaskColumn);
		ShouldHaveMarks(1);

		_fixture.Coordinator.Redo().IsSuccess.Should().BeTrue();
		_grid.ToggleOrientation();
		_fixture.Coordinator.Redo().IsSuccess.Should().BeTrue();

		ShouldHaveMarks(0);
		ShouldHaveMarks(1, RecipeTestDriver.TaskColumn);
	}

	[AvaloniaTheory]
	[InlineData(false)]
	[InlineData(true)]
	public void ClearAllAfterAFlipThenUndo_ShowsTheEarlierStateWithItsMarks(bool startTransposed)
	{
		StartIn(startTransposed);
		ChangeAction(0, RecipeTestDriver.ForLoopActionId);
		ChangeAction(1, RecipeTestDriver.ForLoopActionId);
		_grid.ToggleOrientation();

		ClearCommand.Execute(null);
		ShouldHaveMarks(0);
		ShouldHaveMarks(1);

		_fixture.Coordinator.Undo().IsSuccess.Should().BeTrue();

		CurrentRecipe.Steps[1].ActionKey.Should().Be(RecipeTestDriver.WaitActionId);
		ShouldHaveMarks(0, RecipeTestDriver.TaskColumn);
		ShouldHaveMarks(1);
	}

	// Two signals queued off the UI thread both find the final recipe; the second is a RecipeReplaced of the shown
	// instance.
	[AvaloniaTheory]
	[InlineData(false)]
	[InlineData(true)]
	public void RecipeReplacedOfTheShownRecipe_RestoresNoStaleEntry(bool startTransposed)
	{
		StartIn(startTransposed);
		ChangeAction(0, RecipeTestDriver.ForLoopActionId);
		EditCell(ActiveRow(1), RecipeTestDriver.CommentColumn, "abc");
		_fixture.Coordinator.Undo().IsSuccess.Should().BeTrue();
		ClearByClickAway(ActiveRow(0), RecipeTestDriver.TaskColumn);
		ShouldHaveMarks(0);

		if (startTransposed)
		{
			_grid.TransposedSurface.OnMutation(new MutationSignal.RecipeReplaced());
		}
		else
		{
			_grid.CanonicalSurface.OnMutation(new MutationSignal.RecipeReplaced());
		}

		ShouldHaveMarks(0);
	}

	[AvaloniaFact]
	public async Task StandaloneSurface_CapturesWithoutARouter()
	{
		var fixture = new UIFixture();
		await fixture.InitializeAsync();
		try
		{
			fixture.SeedRecipe(2);
			var surface = fixture.CreateTransposedSurface();
			surface.Initialize();
			fixture.Coordinator.ChangeStepAction(0, RecipeTestDriver.ForLoopActionId).IsSuccess.Should().BeTrue();
			fixture.Coordinator.RemoveStep(1).IsSuccess.Should().BeTrue();

			fixture.Coordinator.Undo().IsSuccess.Should().BeTrue();

			surface.StepColumns[0].Row.ChangedColumns.Should().BeEquivalentTo([RecipeTestDriver.TaskColumn]);
		}
		finally
		{
			await fixture.DisposeAsync();
		}
	}

	private void StartIn(bool transposed)
	{
		if (transposed)
		{
			_grid.ToggleOrientation();
		}

		_grid.Orientation.Should().Be(transposed ? GridOrientation.ColumnsAsSteps : GridOrientation.RowsAsSteps);
	}

	private void ChangeAction(int stepIndex, int actionId)
	{
		_fixture.Coordinator.ChangeStepAction(stepIndex, actionId).IsSuccess.Should().BeTrue();
	}

	private void EditCell(RecipeRowViewModel row, string columnKey, string value)
	{
		var before = CurrentRecipe;

		row.SetPropertyValue(columnKey, value);

		CurrentRecipe.Should().NotBeSameAs(before, "precondition: the edit is accepted");
	}

	private RecipeRowViewModel ActiveRow(int stepIndex)
	{
		return _grid.Orientation == GridOrientation.ColumnsAsSteps
			? _grid.TransposedSurface.StepColumns[stepIndex].Row
			: _grid.CanonicalSurface.RecipeRows[stepIndex];
	}

	private void ClearByClickAway(RecipeRowViewModel row, string columnKey)
	{
		if (_grid.Orientation == GridOrientation.ColumnsAsSteps)
		{
			_grid.TransposedSurface.ClearChangedByClickAway(row, columnKey);
		}
		else
		{
			_grid.CanonicalSurface.ClearChangedByClickAway(row, columnKey);
		}
	}

	private void ShouldHaveMarks(int stepIndex, params string[] keys)
	{
		ActiveRow(stepIndex).ChangedColumns.Should().BeEquivalentTo(keys, $"{_grid.Orientation} row");
	}
}
