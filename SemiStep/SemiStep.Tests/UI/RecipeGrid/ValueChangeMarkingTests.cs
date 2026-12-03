using System.Collections.Immutable;

using Avalonia.Headless.XUnit;

using AwesomeAssertions;

using SemiStep.Core.Recipes;
using SemiStep.Tests.Core.Helpers;
using SemiStep.Tests.UI.Helpers;
using SemiStep.UI.RecipeGrid;

using Xunit;

namespace SemiStep.Tests.UI.RecipeGrid;

[Trait("Component", "UI")]
[Trait("Area", "ChangeHighlight")]
[Trait("Category", "Integration")]
public sealed class ValueChangeMarkingTests : IAsyncLifetime
{
	private const string NestedConfig = "Standalone/NestedActionsValid";
	private const int BranchingActionId = 300;
	private const string SelectorColumn = "branch_sel";
	private const string SubValueColumn = "sub_value";
	private const string SubNoDefaultColumn = "sub_nodefault";
	private const string ManualValue = "1";

	private readonly UIFixture _fixture = new();
	private ActiveRecipeGridSurface _grid = null!;

	public async ValueTask InitializeAsync()
	{
		await _fixture.InitializeAsync();
		_fixture.Coordinator.NewRecipe();
		_grid = CreateGrid(_fixture);
	}

	public ValueTask DisposeAsync()
	{
		return _fixture.DisposeAsync();
	}

	[AvaloniaFact]
	public void ActionChange_ResetsATypedComment_AndMarksIt_OnBothSurfaces()
	{
		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId);
		_fixture.Coordinator.UpdateStepProperty(0, RecipeTestDriver.CommentColumn, "abc");

		_fixture.Coordinator.ChangeStepAction(0, RecipeTestDriver.ForLoopActionId);

		_fixture.Coordinator.CurrentRecipe.Steps[0].Properties[new PropertyId(RecipeTestDriver.CommentColumn)]
			.AsString().Should().BeEmpty();
		foreach (var marks in MarksInBothOrientations(_grid, 0))
		{
			marks.Should().BeEquivalentTo([RecipeTestDriver.CommentColumn, RecipeTestDriver.TaskColumn]);
		}
	}

	[AvaloniaFact]
	public void ActionChange_LeavesACellEmptyBeforeAndAfterUnmarked_OnBothSurfaces()
	{
		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId);

		_fixture.Coordinator.ChangeStepAction(0, RecipeTestDriver.ForLoopActionId);

		foreach (var marks in MarksInBothOrientations(_grid, 0))
		{
			marks.Should().NotContain(RecipeTestDriver.CommentColumn);
			marks.Should().NotContain(RecipeTestDriver.StepDurationColumn, "the new action drops the key");
		}
	}

	[AvaloniaFact]
	public void ActionChange_MarksANumericCellWhoseValueChanged_OnBothSurfaces()
	{
		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId);
		_fixture.Coordinator.UpdateStepProperty(0, RecipeTestDriver.StepDurationColumn, "25");

		_fixture.Coordinator.ChangeStepAction(0, RecipeTestDriver.WithGroupActionId);

		foreach (var marks in MarksInBothOrientations(_grid, 0))
		{
			marks.Should().BeEquivalentTo([RecipeTestDriver.StepDurationColumn, RecipeTestDriver.TargetColumn]);
		}
	}

	[AvaloniaFact]
	public void ActionChange_LeavesANumericCellWithAnEqualValueUnmarked_OnBothSurfaces()
	{
		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId);

		_fixture.Coordinator.ChangeStepAction(0, RecipeTestDriver.WithGroupActionId);

		foreach (var marks in MarksInBothOrientations(_grid, 0))
		{
			marks.Should().BeEquivalentTo([RecipeTestDriver.TargetColumn]);
		}
	}

	[AvaloniaFact]
	public void ActionChange_OnACsvStepWithoutTheCommentKey_LeavesTheCommentUnmarked_OnBothSurfaces()
	{
		InsertCsvStepWithoutComment();

		_fixture.Coordinator.ChangeStepAction(0, RecipeTestDriver.ForLoopActionId);

		foreach (var marks in MarksInBothOrientations(_grid, 0))
		{
			marks.Should().BeEquivalentTo([RecipeTestDriver.TaskColumn]);
		}
	}

	[AvaloniaFact]
	public void ClearAll_RemovesTheWipedCommentMark_AndTurnsHasMarksOff()
	{
		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId);
		_fixture.Coordinator.UpdateStepProperty(0, RecipeTestDriver.CommentColumn, "abc");
		_fixture.Coordinator.ChangeStepAction(0, RecipeTestDriver.ForLoopActionId);
		var hasMarks = false;
		using var subscription = _grid.HasChangedMarks.Subscribe(value => hasMarks = value);
		hasMarks.Should().BeTrue("precondition: the action change left marks");

		_grid.ClearAllChangedMarks();

		MarksInBothOrientations(_grid, 0).Should().OnlyContain(marks => marks.Count == 0);
		hasMarks.Should().BeFalse();
	}

	[AvaloniaFact]
	public async Task SelectorChange_MarksOnlyTheCellsWhoseValueChanged_OnBothSurfaces()
	{
		var nested = new UIFixture();
		await nested.InitializeAsync(NestedConfig);
		try
		{
			var grid = CreateGrid(nested);
			nested.Coordinator.AppendStep(BranchingActionId);
			grid.CanonicalSurface.RecipeRows[0].SetPropertyValue(RecipeTestDriver.CommentColumn, "note");

			grid.CanonicalSurface.RecipeRows[0].SetPropertyValue(SelectorColumn, ManualValue);

			foreach (var marks in MarksInBothOrientations(grid, 0))
			{
				marks.Should().BeEquivalentTo([SubValueColumn, SubNoDefaultColumn]);
			}
		}
		finally
		{
			await nested.DisposeAsync();
		}
	}

	[AvaloniaFact]
	public async Task SelectorChange_OnALoadedStepHoldingAHiddenValue_MarksTheReseededCell_OnBothSurfaces()
	{
		var nested = new UIFixture();
		await nested.InitializeAsync(NestedConfig);
		try
		{
			var loaded = new Step(
				BranchingActionId,
				ImmutableDictionary<PropertyId, PropertyValue>.Empty
					.Add(new PropertyId(SelectorColumn), PropertyValue.FromInt(0))
					.Add(new PropertyId(RecipeTestDriver.CommentColumn), PropertyValue.FromString(string.Empty))
					.Add(new PropertyId(SubValueColumn), PropertyValue.FromFloat(99f)));
			nested.Session.LoadAsCurrentValidated(Recipe.Empty.AppendStep(loaded)).IsSuccess.Should().BeTrue();
			var grid = CreateGrid(nested);

			grid.CanonicalSurface.RecipeRows[0].SetPropertyValue(SelectorColumn, ManualValue);

			nested.Coordinator.CurrentRecipe.Steps[0].Properties[new PropertyId(SubValueColumn)]
				.AsFloat().Should().Be(50f, "precondition: the selector change reseeds the hidden value");
			foreach (var marks in MarksInBothOrientations(grid, 0))
			{
				marks.Should().BeEquivalentTo([SubValueColumn, SubNoDefaultColumn]);
			}
		}
		finally
		{
			await nested.DisposeAsync();
		}
	}

	[AvaloniaFact]
	public async Task SelectorSet_OnACsvStepWithoutTheSelectorKey_LeavesTheSelectorUnmarked_OnBothSurfaces()
	{
		var nested = new UIFixture();
		await nested.InitializeAsync(NestedConfig);
		try
		{
			var csvStep = new Step(
				BranchingActionId,
				ImmutableDictionary<PropertyId, PropertyValue>.Empty
					.Add(new PropertyId(RecipeTestDriver.CommentColumn), PropertyValue.FromString("note")));
			nested.Session.LoadAsCurrentValidated(Recipe.Empty.AppendStep(csvStep)).IsSuccess.Should().BeTrue();
			var grid = CreateGrid(nested);

			grid.CanonicalSurface.RecipeRows[0].SetPropertyValue(SelectorColumn, ManualValue);

			nested.Coordinator.CurrentRecipe.Steps[0].Properties[new PropertyId(SelectorColumn)]
				.AsInt().Should().Be(1, "precondition: the operator set the selector");
			foreach (var marks in MarksInBothOrientations(grid, 0))
			{
				marks.Should().BeEquivalentTo([SubValueColumn, SubNoDefaultColumn]);
			}
		}
		finally
		{
			await nested.DisposeAsync();
		}
	}

	[AvaloniaFact]
	public void MirroredUpdate_AddingAnEmptyStringKey_DoesNotMarkIt()
	{
		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId);
		var row = _grid.CanonicalSurface.RecipeRows[0];
		var withoutComment = WithoutComment(row.CurrentStep);
		row.UpdateStep(withoutComment);

		RecipeRowUpdateSynchronizer.ApplyPropertyUpdate(
			row,
			withoutComment.WithProperty(RecipeTestDriver.CommentColumn, PropertyValue.FromString(string.Empty)));

		row.ChangedColumns.Should().NotContain(RecipeTestDriver.CommentColumn);
	}

	[AvaloniaFact]
	public void MirroredUpdate_AddingANonEmptyKey_MarksIt()
	{
		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId);
		var row = _grid.CanonicalSurface.RecipeRows[0];
		var withoutComment = WithoutComment(row.CurrentStep);
		row.UpdateStep(withoutComment);

		RecipeRowUpdateSynchronizer.ApplyPropertyUpdate(
			row,
			withoutComment.WithProperty(RecipeTestDriver.CommentColumn, PropertyValue.FromString("seeded")));

		row.ChangedColumns.Should().Contain(RecipeTestDriver.CommentColumn);
	}

	[AvaloniaFact]
	public void FirstTypedComment_OnACsvStepWithoutTheKey_IsMarkedOnNeitherSurface()
	{
		InsertCsvStepWithoutComment();

		_grid.CanonicalSurface.RecipeRows[0].SetPropertyValue(RecipeTestDriver.CommentColumn, "first note");

		_fixture.Coordinator.CurrentRecipe.Steps[0].Properties[new PropertyId(RecipeTestDriver.CommentColumn)]
			.AsString().Should().Be("first note");
		foreach (var marks in MarksInBothOrientations(_grid, 0))
		{
			marks.Should().NotContain(RecipeTestDriver.CommentColumn, "an operator value is an edit");
		}
	}

	private static ActiveRecipeGridSurface CreateGrid(UIFixture fixture)
	{
		var grid = fixture.CreateActiveSurface();
		grid.Initialize();
		return grid;
	}

	private void InsertCsvStepWithoutComment()
	{
		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId);
		var csvStep = WithoutComment(_fixture.Coordinator.CurrentRecipe.Steps[0]);
		_fixture.Coordinator.NewRecipe();
		_fixture.Coordinator.InsertSteps(0, [csvStep]);
		_fixture.Coordinator.CurrentRecipe.Steps[0].Properties
			.Should().NotContainKey(new PropertyId(RecipeTestDriver.CommentColumn), "precondition: a CSV blank cell has no key");
	}

	// The marks the shown orientation has, then the marks the flip carries to the other one.
	private static List<IReadOnlySet<string>> MarksInBothOrientations(ActiveRecipeGridSurface grid, int stepIndex)
	{
		var canonicalMarks = grid.CanonicalSurface.RecipeRows[stepIndex].ChangedColumns;
		grid.ToggleOrientation();
		var transposedMarks = grid.TransposedSurface.StepColumns[stepIndex].Row.ChangedColumns;
		grid.ToggleOrientation();
		return [canonicalMarks, transposedMarks];
	}

	private static Step WithoutComment(Step step)
	{
		return step with { Properties = step.Properties.Remove(new PropertyId(RecipeTestDriver.CommentColumn)) };
	}
}
