using AwesomeAssertions;

using Microsoft.Extensions.DependencyInjection;

using SemiStep.Core.Plc;
using SemiStep.Core.Recipes;
using SemiStep.Core.Recipes.Analysis.Warnings;
using SemiStep.Core.Recipes.Errors;
using SemiStep.Tests.Core.Helpers;
using SemiStep.Tests.Helpers;

using Xunit;

namespace SemiStep.Tests.Core;

[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Area", "Characterization")]
public sealed class RecipeSessionBehaviourCharacterizationTests
{
	private const int WaitActionId = RecipeTestDriver.WaitActionId;
	private const int ForLoopActionId = RecipeTestDriver.ForLoopActionId;
	private const int PauseActionId = RecipeTestDriver.PauseActionId;
	private const int EndForLoopActionId = RecipeTestDriver.EndForLoopActionId;
	private const int ValveActionId = RecipeTestDriver.WithGroupActionId;
	private const int UnknownActionId = 9999;
	private const string DurationColumn = RecipeTestDriver.StepDurationColumn;
	private const string CommentColumn = RecipeTestDriver.CommentColumn;
	private const string TargetColumn = RecipeTestDriver.TargetColumn;

	#region Session.Apply

	[Fact]
	public async Task Apply_ValidRecipe_UpdatesCurrent_AndKeepsDirtyTrue()
	{
		var harness = await BuildHarnessAsync();

		harness.Session.MarkSaved();
		harness.Session.IsDirty.Should().BeFalse("MarkSaved was just called");

		var newRecipe = harness.Session.Current.AppendStep(BuildWaitStep(harness, 10f));

		var result = harness.Session.Apply(newRecipe);

		result.IsSuccess.Should().BeTrue();
		harness.Session.Current.StepCount.Should().Be(1);
		harness.Session.IsDirty.Should().BeTrue("any successful Apply flips the session dirty");
	}

	[Fact]
	public async Task Apply_InvalidRecipe_ReturnsFailureAndDoesNotMutateState()
	{
		var harness = await BuildHarnessAsync();

		AppendWait(harness, 1f);
		harness.Session.AppendStep(ForLoopActionId).IsSuccess.Should().BeTrue();
		harness.Session.AppendStep(ForLoopActionId).IsSuccess.Should().BeTrue();
		harness.Session.AppendStep(ForLoopActionId).IsSuccess.Should().BeTrue();
		harness.Session.AppendStep(ForLoopActionId).IsSuccess.Should().BeTrue();
		AppendWait(harness, 1f);
		var stepCountBefore = harness.Session.Current.StepCount;

		var failingResult = harness.Session.AppendStep(EndForLoopActionId);

		failingResult.IsFailed.Should().BeTrue("closing a 4th nested loop exceeds the max nesting depth");
		harness.Session.Current.StepCount.Should().Be(
			stepCountBefore,
			"a rejected Apply must not commit the new recipe to state");
	}

	[Fact]
	public async Task Apply_PushesPriorRecipeOntoUndoStack()
	{
		var harness = await BuildHarnessAsync();

		harness.Session.CanUndo.Should().BeFalse();

		var newRecipe = harness.Session.Current.AppendStep(BuildWaitStep(harness, 10f));
		harness.Session.Apply(newRecipe).IsSuccess.Should().BeTrue();

		harness.Session.CanUndo.Should().BeTrue("Apply pushes the previous recipe so it can be undone");
	}

	#endregion

	#region Session.Reset

	[Fact]
	public async Task Reset_ClearsRecipeAndHistory()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		AppendWait(harness, 10f);

		harness.Session.CanUndo.Should().BeTrue();

		harness.Session.Reset();

		harness.Session.CanUndo.Should().BeFalse("Reset clears the undo history");
		harness.Session.CanRedo.Should().BeFalse("Reset clears the redo history");
		harness.Session.Current.StepCount.Should().Be(0);
	}

	[Fact]
	public async Task Reset_LeavesSessionClean()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		harness.Session.MarkSaved();
		harness.Session.IsDirty.Should().BeFalse();

		harness.Session.Reset();

		harness.Session.IsDirty.Should().BeFalse(
			"an empty recipe (the Reset target) is the same as a freshly saved state — Reset must not surface as Modified");
	}

	#endregion

	#region Session.MarkSaved

	[Fact]
	public async Task MarkSaved_ClearsDirtyButPreservesHistory()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 10f);
		AppendWait(harness, 20f);

		harness.Session.IsDirty.Should().BeTrue();
		harness.Session.CanUndo.Should().BeTrue();

		harness.Session.MarkSaved();

		harness.Session.IsDirty.Should().BeFalse("MarkSaved is the persistence-confirmation signal");
		harness.Session.CanUndo.Should().BeTrue("MarkSaved must not erase the undo stack");
		harness.Session.Current.StepCount.Should().Be(2, "MarkSaved moves the saved point");
	}

	[Fact]
	public async Task UndoBackToSavedState_ClearsDirty_AndRedoAwaySetsItAgain()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 10f);
		harness.Session.MarkSaved();
		harness.Session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();

		harness.Session.Undo().IsSuccess.Should().BeTrue();
		harness.Session.IsDirty.Should().BeFalse("undo returned to the saved state");

		harness.Session.Redo().IsSuccess.Should().BeTrue();
		harness.Session.IsDirty.Should().BeTrue("redo stepped away from the saved state");
	}

	[Fact]
	public async Task RedoBackToSavedState_ClearsDirty_AndUndoAwaySetsItAgain()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 10f);
		harness.Session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		harness.Session.MarkSaved();

		harness.Session.Undo().IsSuccess.Should().BeTrue();
		harness.Session.IsDirty.Should().BeTrue("undo stepped away from the saved state");

		harness.Session.Redo().IsSuccess.Should().BeTrue();
		harness.Session.IsDirty.Should().BeFalse("redo returned to the saved state");

		harness.Session.Undo().IsSuccess.Should().BeTrue();
		harness.Session.IsDirty.Should().BeTrue("undo stepped away from the saved state again");
	}

	#endregion

	#region Session.AppendStep

	[Fact]
	public async Task AppendStep_ValidAction_Succeeds_AndAppendsAtEnd()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);

		var result = harness.Session.AppendStep(WaitActionId);

		result.IsSuccess.Should().BeTrue();
		harness.Session.Current.StepCount.Should().Be(2);
		harness.Session.Current.Steps[^1].ActionKey.Should().Be(WaitActionId);
	}

	[Fact]
	public async Task AppendStep_UnknownActionId_FailsAndDoesNotMutate()
	{
		var harness = await BuildHarnessAsync();

		var stepCountBefore = harness.Session.Current.StepCount;
		var result = harness.Session.AppendStep(UnknownActionId);

		result.IsFailed.Should().BeTrue();
		harness.Session.Current.StepCount.Should().Be(stepCountBefore);
	}

	[Fact]
	public async Task AppendStep_ReturnsSuggestedSelectionAtNewLastIndex()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);

		var result = harness.Session.AppendStep(PauseActionId);

		result.IsSuccess.Should().BeTrue();
		result.Value.SuggestedSelectionIndex.Should().Be(1, "AppendStep reports the index of the newly appended step");
	}

	#endregion

	#region Session.InsertStep / RemoveStep / RemoveSteps

	[Fact]
	public async Task InsertStep_OutOfRangeIndex_Fails()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);

		var result = harness.Session.InsertStep(5, WaitActionId);

		result.IsFailed.Should().BeTrue();
		harness.Session.Current.StepCount.Should().Be(1);
	}

	[Fact]
	public async Task InsertStep_PreservesOrderingOfExistingSteps()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		harness.Session.AppendStep(PauseActionId).IsSuccess.Should().BeTrue();

		harness.Session.InsertStep(1, ForLoopActionId).IsSuccess.Should().BeTrue();

		var steps = harness.Session.Current.Steps;
		steps.Should().HaveCount(3);
		steps[0].ActionKey.Should().Be(WaitActionId);
		steps[1].ActionKey.Should().Be(ForLoopActionId);
		steps[2].ActionKey.Should().Be(PauseActionId);
	}

	[Fact]
	public async Task InsertStep_ReturnsSuggestedSelectionAtInsertIndex()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		harness.Session.AppendStep(PauseActionId).IsSuccess.Should().BeTrue();

		var result = harness.Session.InsertStep(1, ForLoopActionId);

		result.IsSuccess.Should().BeTrue();
		result.Value.SuggestedSelectionIndex.Should().Be(1);
	}

	[Fact]
	public async Task RemoveStep_PreservesOrderingOfRemainingSteps()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		harness.Session.AppendStep(PauseActionId).IsSuccess.Should().BeTrue();
		AppendWait(harness, 15f);

		harness.Session.RemoveStep(1).IsSuccess.Should().BeTrue();

		var steps = harness.Session.Current.Steps;
		steps.Should().HaveCount(2);
		steps[0].ActionKey.Should().Be(WaitActionId);
		steps[1].ActionKey.Should().Be(WaitActionId);
	}

	[Fact]
	public async Task RemoveStep_SuggestsClampedIndex_WhenLastRowRemoved()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		harness.Session.AppendStep(PauseActionId).IsSuccess.Should().BeTrue();

		var result = harness.Session.RemoveStep(1);

		result.IsSuccess.Should().BeTrue();
		result.Value.SuggestedSelectionIndex.Should().Be(0, "removing the last row clamps suggestion to StepCount-1");
	}

	[Fact]
	public async Task RemoveStep_SuggestsNull_WhenRecipeBecomesEmpty()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);

		var result = harness.Session.RemoveStep(0);

		result.IsSuccess.Should().BeTrue();
		result.Value.SuggestedSelectionIndex.Should().BeNull("emptying the recipe leaves no selectable index");
	}

	[Fact]
	public async Task RemoveSteps_NonContiguous_RemovesIntendedIndicesOnly()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		harness.Session.AppendStep(PauseActionId).IsSuccess.Should().BeTrue();
		AppendWait(harness, 15f);
		harness.Session.AppendStep(PauseActionId).IsSuccess.Should().BeTrue();

		harness.Session.RemoveSteps([0, 2]).IsSuccess.Should().BeTrue();

		var steps = harness.Session.Current.Steps;
		steps.Should().HaveCount(2);
		steps[0].ActionKey.Should().Be(PauseActionId);
		steps[1].ActionKey.Should().Be(PauseActionId);
	}

	[Fact]
	public async Task RemoveSteps_OutOfRangeIndex_Fails_AndKeepsRecipeIntact()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		harness.Session.AppendStep(PauseActionId).IsSuccess.Should().BeTrue();

		var result = harness.Session.RemoveSteps([0, 999]);

		result.IsFailed.Should().BeTrue();
		harness.Session.Current.StepCount.Should().Be(2);
	}

	#endregion

	#region Session.InsertSteps

	[Fact]
	public async Task InsertSteps_AtEnd_AppendsInOrder()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);

		var stepsToInsert = new List<Step>
		{
			BuildWaitStep(harness, 11f),
			BuildPauseStep(harness)
		};

		harness.Session.InsertSteps(1, stepsToInsert).IsSuccess.Should().BeTrue();

		var steps = harness.Session.Current.Steps;
		steps.Should().HaveCount(3);
		steps[1].ActionKey.Should().Be(WaitActionId);
		steps[2].ActionKey.Should().Be(PauseActionId);
	}

	[Fact]
	public async Task InsertSteps_OutOfRangeStartIndex_Fails()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);

		var stepsToInsert = new List<Step> { BuildPauseStep(harness) };

		var result = harness.Session.InsertSteps(99, stepsToInsert);

		result.IsFailed.Should().BeTrue();
		harness.Session.Current.StepCount.Should().Be(1);
	}

	[Fact]
	public async Task InsertSteps_ReturnsSuggestedSelectionAtStartIndex()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);

		var stepsToInsert = new List<Step>
		{
			BuildPauseStep(harness),
			BuildWaitStep(harness, 7f)
		};

		var result = harness.Session.InsertSteps(0, stepsToInsert);

		result.IsSuccess.Should().BeTrue();
		result.Value.SuggestedSelectionIndex.Should().Be(0);
	}

	#endregion

	#region Session.ChangeStepAction

	[Fact]
	public async Task ChangeStepAction_ReplacesActionAndResetsToDefaults()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 10f);

		harness.Session.ChangeStepAction(0, ForLoopActionId).IsSuccess.Should().BeTrue();

		var step = harness.Session.Current.Steps[0];
		step.ActionKey.Should().Be(ForLoopActionId);
		step.Properties.ContainsKey(new PropertyId(DurationColumn))
			.Should().BeFalse("the For action does not define a step_duration column");
	}

	[Fact]
	public async Task ChangeStepAction_OutOfRangeIndex_Fails()
	{
		var harness = await BuildHarnessAsync();

		var result = harness.Session.ChangeStepAction(0, WaitActionId);

		result.IsFailed.Should().BeTrue();
	}

	[Fact]
	public async Task ChangeStepAction_SameActionId_RebuildsStepToDefaults()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 10f);
		harness.Session.UpdateStepProperty(0, DurationColumn, "42").IsSuccess.Should().BeTrue();

		var durationBefore = harness.Session.Current.Steps[0]
			.Properties[new PropertyId(DurationColumn)]
			.AsFloat();
		durationBefore.Should().Be(42f);

		harness.Session.ChangeStepAction(0, WaitActionId).IsSuccess.Should().BeTrue();

		var durationAfter = harness.Session.Current.Steps[0]
			.Properties[new PropertyId(DurationColumn)]
			.AsFloat();
		durationAfter.Should().Be(10f, "the merged implementation preserves the legacy behaviour: rebuild from defaults even when the action id is unchanged");
	}

	[Fact]
	public async Task ChangeStepAction_ReturnsSuggestedSelectionAtTargetIndex()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 10f);
		harness.Session.AppendStep(PauseActionId).IsSuccess.Should().BeTrue();

		var result = harness.Session.ChangeStepAction(0, PauseActionId);

		result.IsSuccess.Should().BeTrue();
		result.Value.SuggestedSelectionIndex.Should().Be(0);
	}

	#endregion

	#region Session.UpdateStepProperty

	[Fact]
	public async Task UpdateStepProperty_ValidValue_UpdatesProperty()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);

		var result = harness.Session.UpdateStepProperty(
			0,
			CommentColumn,
			"hello");

		result.IsSuccess.Should().BeTrue();
		harness.Session.Current.Steps[0]
			.Properties[new PropertyId(CommentColumn)]
			.AsString()
			.Should().Be("hello");
	}

	[Fact]
	public async Task UpdateStepProperty_UnknownColumn_Fails()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);

		var result = harness.Session.UpdateStepProperty(0, "no_such_column", "1");

		result.IsFailed.Should().BeTrue();
	}

	[Fact]
	public async Task UpdateStepProperty_NonParsableValue_Fails()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);

		var result = harness.Session.UpdateStepProperty(0, DurationColumn, "not-a-number");

		result.IsFailed.Should().BeTrue();
	}

	#endregion

	#region Session.UpdateStepForSelectorChange

	[Fact]
	[Trait("Area", "NestedActions")]
	public async Task UpdateStepForSelectorChange_DropsSeedsAndSetsSelector_InOneApply()
	{
		var harness = await BuildHarnessAsync();
		harness.Session.AppendStep(ValveActionId).IsSuccess.Should().BeTrue();
		harness.Session.UpdateStepProperty(0, CommentColumn, "keep-me").IsSuccess.Should().BeTrue();

		var result = harness.Session.UpdateStepForSelectorChange(
			0,
			TargetColumn,
			"2",
			columnsToDrop: [CommentColumn],
			columnsToSeed: [DurationColumn]);

		result.IsSuccess.Should().BeTrue();

		var step = harness.Session.Current.Steps[0];
		step.Properties[new PropertyId(TargetColumn)].AsInt().Should().Be(2, "selector value is applied");
		step.Properties.ContainsKey(new PropertyId(CommentColumn))
			.Should().BeFalse("dropped column is removed");
		step.Properties[new PropertyId(DurationColumn)].AsFloat().Should().Be(10f, "seeded column gets its resolved default");
	}

	[Fact]
	[Trait("Area", "NestedActions")]
	public async Task UpdateStepForSelectorChange_ProducesExactlyOneUndoSnapshot()
	{
		var harness = await BuildHarnessAsync();
		harness.Session.AppendStep(ValveActionId).IsSuccess.Should().BeTrue();

		var stepBefore = harness.Session.Current.Steps[0];

		harness.Session.UpdateStepForSelectorChange(
			0,
			TargetColumn,
			"2",
			columnsToDrop: [CommentColumn],
			columnsToSeed: [DurationColumn])
			.IsSuccess.Should().BeTrue();

		harness.Session.Undo().IsSuccess.Should().BeTrue();
		harness.Session.Current.Steps[0].Should().Be(stepBefore,
			"a batched selector change is a single undo unit regardless of how many columns it drops or seeds");
		harness.Session.Undo().IsSuccess.Should().BeTrue();
		harness.Session.Current.StepCount.Should().Be(0, "the next undo entry is the append");
		harness.Session.CanUndo.Should().BeFalse();
	}

	[Fact]
	[Trait("Area", "NestedActions")]
	public async Task UpdateStepForSelectorChange_SingleUndo_RestoresSelectorAndDroppedValues()
	{
		var harness = await BuildHarnessAsync();
		harness.Session.AppendStep(ValveActionId).IsSuccess.Should().BeTrue();
		harness.Session.UpdateStepProperty(0, TargetColumn, "1").IsSuccess.Should().BeTrue();
		harness.Session.UpdateStepProperty(0, CommentColumn, "manual-branch").IsSuccess.Should().BeTrue();

		harness.Session.UpdateStepForSelectorChange(
			0,
			TargetColumn,
			"2",
			columnsToDrop: [CommentColumn],
			columnsToSeed: [DurationColumn])
			.IsSuccess.Should().BeTrue();

		harness.Session.Undo().IsSuccess.Should().BeTrue();

		var step = harness.Session.Current.Steps[0];
		step.Properties[new PropertyId(TargetColumn)].AsInt()
			.Should().Be(1, "one Undo restores the prior selector value");
		step.Properties[new PropertyId(CommentColumn)].AsString()
			.Should().Be("manual-branch", "the same Undo restores the dropped value in one step");
	}

	[Fact]
	[Trait("Area", "NestedActions")]
	public async Task UpdateStepForSelectorChange_InvalidSelectorValue_FailsAndDoesNotMutate()
	{
		var harness = await BuildHarnessAsync();
		harness.Session.AppendStep(ValveActionId).IsSuccess.Should().BeTrue();

		var result = harness.Session.UpdateStepForSelectorChange(
			0,
			TargetColumn,
			"not-a-number",
			columnsToDrop: [],
			columnsToSeed: []);

		result.IsFailed.Should().BeTrue();
		harness.Session.Current.Steps[0].Properties.ContainsKey(new PropertyId(CommentColumn))
			.Should().BeTrue("a rejected batched edit must not mutate the step");
	}

	[Fact]
	[Trait("Area", "NestedActions")]
	public async Task UpdateStepProperty_StillSingleUndoUnit_Unchanged()
	{
		var harness = await BuildHarnessAsync();
		harness.Session.AppendStep(ValveActionId).IsSuccess.Should().BeTrue();
		harness.Session.UpdateStepProperty(0, CommentColumn, "first").IsSuccess.Should().BeTrue();

		harness.Session.UpdateStepProperty(0, CommentColumn, "second").IsSuccess.Should().BeTrue();

		harness.Session.Undo().IsSuccess.Should().BeTrue();
		harness.Session.Current.Steps[0].Properties[new PropertyId(CommentColumn)].AsString()
			.Should().Be("first", "one Undo reverts a single-property edit");
	}

	#endregion

	#region History (undo / redo)

	[Fact]
	public async Task Undo_RestoresPreviousRecipe()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		harness.Session.AppendStep(PauseActionId).IsSuccess.Should().BeTrue();

		harness.Session.Current.StepCount.Should().Be(2);

		harness.Session.Undo().IsSuccess.Should().BeTrue();

		harness.Session.Current.StepCount.Should().Be(1);
		harness.Session.Current.Steps[0].ActionKey.Should().Be(WaitActionId);
	}

	[Fact]
	public async Task Undo_WithEmptyUndoStack_Fails()
	{
		var harness = await BuildHarnessAsync();

		var result = harness.Session.Undo();

		result.IsFailed.Should().BeTrue();
	}

	[Fact]
	public async Task Redo_RestoresState_AfterUndo()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		harness.Session.AppendStep(PauseActionId).IsSuccess.Should().BeTrue();

		harness.Session.Undo().IsSuccess.Should().BeTrue();
		harness.Session.CanRedo.Should().BeTrue();

		harness.Session.Redo().IsSuccess.Should().BeTrue();

		harness.Session.Current.StepCount.Should().Be(2);
		harness.Session.Current.Steps[1].ActionKey.Should().Be(PauseActionId);
	}

	[Fact]
	public async Task Redo_WithEmptyRedoStack_Fails()
	{
		var harness = await BuildHarnessAsync();

		var result = harness.Session.Redo();

		result.IsFailed.Should().BeTrue();
	}

	[Fact]
	public async Task NewMutationAfterUndo_ClearsRedoStack()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		harness.Session.AppendStep(PauseActionId).IsSuccess.Should().BeTrue();

		harness.Session.Undo().IsSuccess.Should().BeTrue();
		harness.Session.CanRedo.Should().BeTrue();

		harness.Session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();

		harness.Session.CanRedo.Should().BeFalse("any new mutation discards the redo stack");
	}

	#endregion

	#region LoadAsCurrent / LoadAsCurrentValidated

	[Fact]
	public async Task LoadAsCurrentValidated_ReplacesRecipeAndClearsUndoRedo()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		AppendWait(harness, 10f);

		harness.Session.Undo();
		harness.Session.CanRedo.Should().BeTrue();
		harness.Session.CanUndo.Should().BeTrue();

		var loaded = Recipe.Empty.AppendStep(BuildPauseStep(harness));

		harness.Session.LoadAsCurrentValidated(loaded).IsSuccess.Should().BeTrue();

		harness.Session.Current.StepCount.Should().Be(1);
		harness.Session.Current.Steps[0].ActionKey.Should().Be(PauseActionId);
		harness.Session.CanUndo.Should().BeFalse("LoadAsCurrent represents a fresh editing session");
		harness.Session.CanRedo.Should().BeFalse("LoadAsCurrent must wipe the redo stack");
	}

	[Fact]
	public async Task LoadAsCurrentValidated_RejectsInvalidRecipe_AndLeavesStateUnchanged()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);

		var bogusRecipe = Recipe.Empty.AppendStep(new Step(
			UnknownActionId,
			[]));

		var result = harness.Session.LoadAsCurrentValidated(bogusRecipe);

		result.IsFailed.Should().BeTrue();
		harness.Session.Current.StepCount.Should().Be(1, "validation failure must not replace the live recipe");
		harness.Session.Current.Steps[0].ActionKey.Should().Be(WaitActionId);
	}

	[Fact]
	public async Task LoadAsCurrentValidated_AcceptsValidRecipe_AndReplacesState()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);

		var validRecipe = Recipe.Empty
			.AppendStep(BuildPauseStep(harness))
			.AppendStep(BuildWaitStep(harness, 7f));

		var result = harness.Session.LoadAsCurrentValidated(validRecipe);

		result.IsSuccess.Should().BeTrue();
		harness.Session.Current.StepCount.Should().Be(2);
		harness.Session.CanUndo.Should().BeFalse("a validated load resets history");
	}

	#endregion

	#region Snapshot / Query surface

	[Fact]
	public async Task Snapshot_AfterMutation_ReflectsCurrentRecipe()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		AppendWait(harness, 10f);

		var snapshot = harness.Session.Snapshot;

		snapshot.IsSuccess.Should().BeTrue();
		snapshot.Value.Recipe.StepCount.Should().Be(2);
		snapshot.Value.TotalDuration.Should().Be(TimeSpan.FromSeconds(15));
	}

	[Fact]
	public async Task CanUndoCanRedo_ReflectHistoryState()
	{
		var harness = await BuildHarnessAsync();

		harness.Session.CanUndo.Should().BeFalse();
		harness.Session.CanRedo.Should().BeFalse();

		harness.Session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();

		harness.Session.CanUndo.Should().BeTrue();
		harness.Session.CanRedo.Should().BeFalse();

		harness.Session.Undo().IsSuccess.Should().BeTrue();

		harness.Session.CanUndo.Should().BeFalse();
		harness.Session.CanRedo.Should().BeTrue();
	}

	[Fact]
	public async Task DirtyFlag_TogglesOnApplyAndMarkSaved()
	{
		var harness = await BuildHarnessAsync();

		harness.Session.MarkSaved();
		harness.Session.IsDirty.Should().BeFalse();

		harness.Session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		harness.Session.IsDirty.Should().BeTrue("any successful mutation flips IsDirty");

		harness.Session.MarkSaved();
		harness.Session.IsDirty.Should().BeFalse();
	}

	#endregion

	#region Sync notification pins

	[Fact]
	public async Task Apply_Accepted_NotifiesSyncOnceWithPostChangeState()
	{
		var harness = await BuildHarnessAsync();
		var sync = EnableSync(harness);

		harness.Session.Apply(harness.Session.Current.AppendStep(BuildWaitStep(harness, 5f))).IsSuccess
			.Should().BeTrue();

		ShouldHaveSingleNotificationOfCurrentState(harness, sync);
	}

	[Fact]
	public async Task Undo_Accepted_NotifiesSyncOnceWithPostChangeState()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		var sync = EnableSync(harness);

		harness.Session.Undo().IsSuccess.Should().BeTrue();

		ShouldHaveSingleNotificationOfCurrentState(harness, sync);
	}

	[Fact]
	public async Task Redo_Accepted_NotifiesSyncOnceWithPostChangeState()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		harness.Session.Undo().IsSuccess.Should().BeTrue();
		var sync = EnableSync(harness);

		harness.Session.Redo().IsSuccess.Should().BeTrue();

		ShouldHaveSingleNotificationOfCurrentState(harness, sync);
	}

	[Fact]
	public async Task Reset_NotifiesSyncOnceWithPostChangeState()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		var sync = EnableSync(harness);

		harness.Session.Reset();

		ShouldHaveSingleNotificationOfCurrentState(harness, sync);
	}

	[Fact]
	public async Task LoadAsCurrentValidated_Success_NotifiesSyncOnceWithPostChangeState()
	{
		var harness = await BuildHarnessAsync();
		var sync = EnableSync(harness);

		harness.Session.LoadAsCurrentValidated(Recipe.Empty.AppendStep(BuildPauseStep(harness))).IsSuccess
			.Should().BeTrue();

		ShouldHaveSingleNotificationOfCurrentState(harness, sync);
	}

	[Fact]
	public async Task LoadAsCurrentValidated_FailedAnalysis_DoesNotNotifySync()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		var failingRecipe = BuildRecipeFailingAnalysis(harness);
		var sync = EnableSync(harness);

		harness.Session.LoadAsCurrentValidated(failingRecipe).HasError<MaxLoopNestingDepthExceededError>()
			.Should().BeTrue();

		sync.NotifyRecipeChangedCalls.Should().BeEmpty();
	}

	[Fact]
	public async Task RejectedEdit_DoesNotNotifySync()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		var sync = EnableSync(harness);

		harness.Session.UpdateStepProperty(0, DurationColumn, "not a number").IsFailed.Should().BeTrue();

		sync.NotifyRecipeChangedCalls.Should().BeEmpty();
	}

	[Fact]
	public async Task UndoOnEmptyStack_DoesNotNotifySync()
	{
		var harness = await BuildHarnessAsync();
		var sync = EnableSync(harness);

		harness.Session.Undo().IsFailed.Should().BeTrue();

		sync.NotifyRecipeChangedCalls.Should().BeEmpty();
	}

	[Fact]
	public async Task LoadAsCurrentValidated_Rejected_DoesNotNotifySync()
	{
		var harness = await BuildHarnessAsync();
		var sync = EnableSync(harness);
		var bogusRecipe = Recipe.Empty.AppendStep(new Step(UnknownActionId, []));

		harness.Session.LoadAsCurrentValidated(bogusRecipe).IsFailed.Should().BeTrue();

		sync.NotifyRecipeChangedCalls.Should().BeEmpty();
	}

	#endregion

	#region History pins

	[Fact]
	public async Task ThreeUndos_ThenThreeRedos_RestoreEachStateInOrder()
	{
		var harness = await BuildHarnessAsync();
		harness.Session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		harness.Session.AppendStep(PauseActionId).IsSuccess.Should().BeTrue();
		harness.Session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();

		harness.Session.Undo().IsSuccess.Should().BeTrue();
		harness.Session.Undo().IsSuccess.Should().BeTrue();
		harness.Session.Undo().IsSuccess.Should().BeTrue();
		harness.Session.Current.StepCount.Should().Be(0);

		harness.Session.Redo().IsSuccess.Should().BeTrue();
		harness.Session.Current.Steps.Select(s => s.ActionKey).Should().Equal(WaitActionId);

		harness.Session.Redo().IsSuccess.Should().BeTrue();
		harness.Session.Current.Steps.Select(s => s.ActionKey).Should().Equal(WaitActionId, PauseActionId);

		harness.Session.Redo().IsSuccess.Should().BeTrue();
		harness.Session.Current.Steps.Select(s => s.ActionKey).Should()
			.Equal(WaitActionId, PauseActionId, WaitActionId);

		var fourthRedo = harness.Session.Redo();

		fourthRedo.Errors.Should().ContainSingle().Which.Should().BeOfType<NoStateToRedoError>();
	}

	[Fact]
	public async Task HistoryDepth_KeepsTheLatestHundredUndoEntries()
	{
		var harness = await BuildHarnessAsync();
		for (var i = 0; i < 101; i++)
		{
			harness.Session.AppendStep(PauseActionId).IsSuccess.Should().BeTrue();
		}

		for (var i = 0; i < 100; i++)
		{
			harness.Session.Undo().IsSuccess.Should().BeTrue();
		}

		harness.Session.Current.StepCount.Should().Be(1, "the entry for the empty recipe was dropped by the cap");
		harness.Session.Undo().Errors.Should().ContainSingle().Which.Should().BeOfType<NoStateToUndoError>();
	}

	[Fact]
	public async Task EmptyStacks_FailWithTypedErrors()
	{
		var harness = await BuildHarnessAsync();

		harness.Session.Undo().Errors.Should().ContainSingle().Which.Should().BeOfType<NoStateToUndoError>();
		harness.Session.Redo().Errors.Should().ContainSingle().Which.Should().BeOfType<NoStateToRedoError>();
	}

	[Fact]
	public async Task UndoAndRedo_AfterMarkSaved_SetDirty()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);

		harness.Session.MarkSaved();
		harness.Session.Undo().IsSuccess.Should().BeTrue();
		harness.Session.IsDirty.Should().BeTrue();

		harness.Session.MarkSaved();
		harness.Session.Redo().IsSuccess.Should().BeTrue();
		harness.Session.IsDirty.Should().BeTrue();
	}

	[Fact]
	public async Task LoadAsCurrentValidated_Success_SetsDirty()
	{
		var harness = await BuildHarnessAsync();
		harness.Session.MarkSaved();

		harness.Session.LoadAsCurrentValidated(Recipe.Empty.AppendStep(BuildPauseStep(harness))).IsSuccess
			.Should().BeTrue();

		harness.Session.IsDirty.Should().BeTrue();
	}

	[Fact]
	public async Task LoadAsCurrentValidated_FailedAnalysis_LeavesRecipeHistoryAndDirtyFlagUnchanged()
	{
		var harness = await BuildHarnessAsync();
		var failingRecipe = BuildRecipeFailingAnalysis(harness);
		AppendWait(harness, 1f);
		AppendWait(harness, 2f);
		harness.Session.Undo().IsSuccess.Should().BeTrue();
		harness.Session.MarkSaved();
		var snapshotBefore = harness.Session.Snapshot;

		var result = harness.Session.LoadAsCurrentValidated(failingRecipe);

		result.HasError<MaxLoopNestingDepthExceededError>().Should().BeTrue();
		harness.Session.Snapshot.Should().BeSameAs(snapshotBefore);
		harness.Session.CanUndo.Should().BeTrue();
		harness.Session.CanRedo.Should().BeTrue();
		harness.Session.IsDirty.Should().BeFalse();
	}

	#endregion

	#region Index pins

	[Theory]
	[InlineData(-1)]
	[InlineData(2)]
	public async Task StepIndexOutOfRange_FailsWithStepIndexError(int index)
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		AppendWait(harness, 10f);

		var result = harness.Session.RemoveStep(index);

		result.Errors.Should().ContainSingle().Which.Should().BeOfType<StepIndexOutOfRangeError>();
		harness.Session.Current.StepCount.Should().Be(2);
	}

	[Theory]
	[InlineData(-1)]
	[InlineData(3)]
	public async Task InsertIndexOutOfRange_FailsWithInsertIndexError(int index)
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		AppendWait(harness, 10f);

		var result = harness.Session.InsertStep(index, PauseActionId);

		result.Errors.Should().ContainSingle().Which.Should().BeOfType<InsertIndexOutOfRangeError>();
		harness.Session.Current.StepCount.Should().Be(2);
	}

	[Theory]
	[InlineData(-1)]
	[InlineData(2)]
	public async Task StepEditWithBadIndex_FailsWithStepIndexError(int index)
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		AppendWait(harness, 10f);

		var propertyResult = harness.Session.UpdateStepProperty(index, DurationColumn, "3");
		var selectorResult = harness.Session.UpdateStepForSelectorChange(index, TargetColumn, "2", [], []);

		propertyResult.Errors.Should().ContainSingle().Which.Should().BeOfType<StepIndexOutOfRangeError>();
		selectorResult.Errors.Should().ContainSingle().Which.Should().BeOfType<StepIndexOutOfRangeError>();
		harness.Session.Current.StepCount.Should().Be(2);
	}

	[Fact]
	public async Task InsertAtStepCount_Succeeds()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		AppendWait(harness, 10f);

		harness.Session.InsertStep(2, PauseActionId).IsSuccess.Should().BeTrue();

		harness.Session.Current.Steps[2].ActionKey.Should().Be(PauseActionId);
	}

	[Fact]
	public async Task BadIndexAndUnknownAction_ReportTheIndexError()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);

		harness.Session.InsertStep(99, UnknownActionId).Errors
			.Should().ContainSingle().Which.Should().BeOfType<InsertIndexOutOfRangeError>();
		harness.Session.ChangeStepAction(99, UnknownActionId).Errors
			.Should().ContainSingle().Which.Should().BeOfType<StepIndexOutOfRangeError>();
	}

	[Fact]
	public async Task RemoveSteps_DuplicateIndices_RemoveTheStepOnce()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		harness.Session.AppendStep(PauseActionId).IsSuccess.Should().BeTrue();
		AppendWait(harness, 15f);

		harness.Session.RemoveSteps([1, 1]).IsSuccess.Should().BeTrue();

		harness.Session.Current.Steps.Select(s => s.ActionKey).Should().Equal(WaitActionId, WaitActionId);
	}

	[Fact]
	public async Task RemoveSteps_FailsOnFirstBadIndexInInputOrder()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		AppendWait(harness, 10f);

		var result = harness.Session.RemoveSteps([7, 0, 5]);

		result.Errors.Should().ContainSingle().Which.Should().BeOfType<StepIndexOutOfRangeError>()
			.Which.Index.Should().Be(7);
		harness.Session.Current.StepCount.Should().Be(2);
	}

	#endregion

	#region Tail pins

	[Fact]
	public async Task AppendStep_WithAnalysisWarning_CarriesTheWarning()
	{
		var harness = await BuildHarnessAsync();

		var result = harness.Session.AppendStep(ForLoopActionId);

		result.IsSuccess.Should().BeTrue();
		result.Reasons.OfType<UnclosedForLoopWarning>().Should().ContainSingle();
	}

	[Fact]
	public async Task UpdateStepProperty_WithAnalysisWarning_CarriesTheWarning()
	{
		var harness = await BuildHarnessAsync();
		harness.Session.AppendStep(ForLoopActionId).IsSuccess.Should().BeTrue();
		harness.Session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();

		var result = harness.Session.UpdateStepProperty(1, DurationColumn, "3");

		result.IsSuccess.Should().BeTrue();
		result.Reasons.OfType<UnclosedForLoopWarning>().Should().ContainSingle();
	}

	[Fact]
	public async Task RemoveSteps_SuggestsLowestRemovedIndex()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		AppendWait(harness, 10f);
		AppendWait(harness, 15f);
		AppendWait(harness, 20f);

		var result = harness.Session.RemoveSteps([2, 0]);

		result.Value.SuggestedSelectionIndex.Should().Be(0);
	}

	[Fact]
	public async Task RemoveSteps_ClampsSuggestionToLastRow()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		AppendWait(harness, 10f);
		AppendWait(harness, 15f);
		AppendWait(harness, 20f);

		var result = harness.Session.RemoveSteps([3, 2]);

		result.Value.SuggestedSelectionIndex.Should().Be(1);
	}

	[Fact]
	public async Task RemoveStep_SuggestsSameIndex_WhenMiddleRowRemoved()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		AppendWait(harness, 10f);
		AppendWait(harness, 15f);

		var result = harness.Session.RemoveStep(1);

		result.Value.SuggestedSelectionIndex.Should().Be(1);
	}

	[Fact]
	public async Task RemoveSteps_AllSteps_SuggestsNoSelection()
	{
		var harness = await BuildHarnessAsync();
		AppendWait(harness, 5f);
		AppendWait(harness, 10f);

		var result = harness.Session.RemoveSteps([0, 1]);

		result.Value.SuggestedSelectionIndex.Should().BeNull();
	}

	#endregion

	#region Helpers

	private static async Task<Harness> BuildHarnessAsync()
	{
		var (services, session, _) = await CoreTestHelper.BuildAsync("WithGroups");
		return new Harness(services, session);
	}

	private static StubPlcSyncService EnableSync(Harness harness)
	{
		var sync = (StubPlcSyncService)harness.Services.GetRequiredService<IPlcSyncService>();
		sync.SetSyncEnabled(true);
		sync.NotifyRecipeChangedCalls.Clear();
		return sync;
	}

	private static void ShouldHaveSingleNotificationOfCurrentState(Harness harness, StubPlcSyncService sync)
	{
		var call = sync.NotifyRecipeChangedCalls.Should().ContainSingle().Which;
		call.Recipe.Should().BeSameAs(harness.Session.Current);
		call.IsValid.Should().Be(harness.Session.IsValid);
	}

	/// <summary>Builds a recipe whose analysis fails: a fourth nested loop exceeds the depth limit.</summary>
	private static Recipe BuildRecipeFailingAnalysis(Harness harness)
	{
		var recipe = Recipe.Empty.AppendStep(BuildWaitStep(harness, 1f));
		for (var i = 0; i < 4; i++)
		{
			recipe = recipe.AppendStep(BuildStep(harness, ForLoopActionId));
		}

		return recipe
			.AppendStep(BuildWaitStep(harness, 1f))
			.AppendStep(BuildStep(harness, EndForLoopActionId));
	}

	private static void AppendWait(Harness harness, float durationSeconds)
	{
		harness.Session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		var lastIndex = harness.Session.Current.StepCount - 1;
		harness.Session.UpdateStepProperty(
				lastIndex,
				DurationColumn,
				durationSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture))
			.IsSuccess.Should().BeTrue();
	}

	private static Step BuildWaitStep(Harness harness, float durationSeconds)
	{
		var registry = harness.Services.GetRequiredService<RecipeMetadataRegistry>();
		var action = registry.GetAction(WaitActionId).Value;

		var step = StepInitializer.Create(action, registry);
		return step.WithProperty(
			DurationColumn,
			PropertyValue.FromFloat(durationSeconds));
	}

	private static Step BuildPauseStep(Harness harness)
	{
		return BuildStep(harness, PauseActionId);
	}

	private static Step BuildStep(Harness harness, int actionId)
	{
		var registry = harness.Services.GetRequiredService<RecipeMetadataRegistry>();
		var action = registry.GetAction(actionId).Value;

		return StepInitializer.Create(action, registry);
	}

	private sealed record Harness(
		IServiceProvider Services,
		RecipeSession Session);

	#endregion
}
