using AwesomeAssertions;

using Microsoft.Extensions.Logging.Abstractions;

using SemiStep.Core.Plc.S7.Serialization;
using SemiStep.Core.Recipes;
using SemiStep.Core.Recipes.Analysis;
using SemiStep.Core.Recipes.Errors;
using SemiStep.Core.Recipes.Formulas;
using SemiStep.Core.Recipes.Helpers;
using SemiStep.Tests.Helpers;

using Xunit;

namespace SemiStep.Tests.Core.Integration.Recipes;

[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("Area", "NestedActions")]
public sealed class RecipeSessionVariantBranchTests
{
	private static readonly PropertyId _pressureId = new(VariantBranchTestFixture.SharedKey);
	private static readonly PropertyId _selectorId = new(VariantBranchTestFixture.PressureSelectorKey);

	[Fact]
	public void Create_ExplicitSelectorDefault_SeedsMatchingBranchVariantWithoutOuterFallbackLeak()
	{
		var registry = VariantBranchTestFixture.BuildRegistry();
		var action = registry.GetAction(VariantBranchTestFixture.PressureActionId).Value;

		var step = StepInitializer.Create(action, registry);

		step.Properties[_selectorId].AsInt().Should().Be(2);
		step.Properties[_pressureId].AsFloat().Should().Be(1000f, "branch 2 default wins over outer default 50");
		step.Properties[new PropertyId("sensor_only")].AsFloat().Should().Be(2000f);
		step.Properties.Should().NotContainKey(new PropertyId("position_only"));
	}

	[Fact]
	public void Create_NoSelectorDefault_SeedsGroupMinKeyBranchVariant()
	{
		var registry = VariantBranchTestFixture.BuildRegistry();
		var action = registry.GetAction(VariantBranchTestFixture.MinKeyActionId).Value;

		var step = StepInitializer.Create(action, registry);

		step.Properties[new PropertyId("min_source")].AsInt().Should().Be(1);
		step.Properties[_pressureId].AsFloat().Should().Be(50f);
	}

	[Fact]
	public void UpdateStepForSelectorChange_UncoveredThirdValue_LeavesSharedKeyUnseededAndInactive()
	{
		var registry = VariantBranchTestFixture.BuildRegistry();
		var session = BuildSession(registry);
		session.AppendStep(VariantBranchTestFixture.PressureActionId).IsSuccess.Should().BeTrue();

		var result = session.UpdateStepForSelectorChange(
			0,
			VariantBranchTestFixture.PressureSelectorKey,
			"3",
			columnsToDrop: [VariantBranchTestFixture.SharedKey, "sensor_only"],
			columnsToSeed: ["other_only"]);

		result.IsSuccess.Should().BeTrue();
		var action = registry.GetAction(VariantBranchTestFixture.PressureActionId).Value;
		var updated = session.Current.Steps[0];
		updated.Properties.Should().NotContainKey(_pressureId);
		updated.Properties[new PropertyId("other_only")].AsFloat().Should().Be(7f);
		ActiveColumnSetResolver.Resolve(action, updated).Should().NotContain(VariantBranchTestFixture.SharedKey);
	}

	[Fact]
	public void UpdateStepForSelectorChange_ActiveToActiveVariantSwitch_OverwritesWithNewBranchDefaultInOneUndo()
	{
		var registry = VariantBranchTestFixture.BuildRegistry();
		var session = BuildSession(registry);
		session.AppendStep(VariantBranchTestFixture.PressureActionId).IsSuccess.Should().BeTrue();
		var before = session.Current.Steps[0];

		var result = session.UpdateStepForSelectorChange(
			0,
			VariantBranchTestFixture.PressureSelectorKey,
			"1",
			columnsToDrop: ["sensor_only"],
			columnsToSeed: [VariantBranchTestFixture.SharedKey, "position_only"]);

		result.IsSuccess.Should().BeTrue();
		var updated = session.Current.Steps[0];
		updated.Properties[_pressureId].AsFloat().Should().Be(50f);
		updated.Properties[new PropertyId("position_only")].AsFloat().Should().Be(11f);
		updated.Properties.Should().NotContainKey(new PropertyId("sensor_only"));

		session.Undo().IsSuccess.Should().BeTrue();
		session.Current.Steps[0].Should().Be(before, "selector, shared value and branch-only values revert in one undo");

		session.Redo().IsSuccess.Should().BeTrue();
		session.Current.Steps[0].Properties[_pressureId].AsFloat().Should().Be(50f);
	}

	[Fact]
	public void UpdateStepForSelectorChange_Depth2InnerSelectorDefault_SeedsDeeperVariantAndBranchOnlyInOneUndo()
	{
		var registry = VariantBranchTestFixture.BuildRegistry();
		var session = BuildSession(registry);
		session.AppendStep(VariantBranchTestFixture.Depth2ActionId).IsSuccess.Should().BeTrue();
		var before = session.Current.Steps[0];

		var result = session.UpdateStepForSelectorChange(
			0,
			"outer_mode",
			"1",
			columnsToDrop: ["other_outer"],
			columnsToSeed: ["inner_mode"]);

		result.IsSuccess.Should().BeTrue();
		var updated = session.Current.Steps[0];
		updated.Properties[new PropertyId("inner_mode")].AsInt().Should().Be(2);
		updated.Properties[new PropertyId("deep_value")].AsFloat().Should().Be(4444f);
		updated.Properties[new PropertyId("deep_other")].AsFloat().Should().Be(55f);
		updated.Properties.Should().NotContainKey(new PropertyId("deep_only"));
		updated.Properties.Should().NotContainKey(new PropertyId("other_outer"));

		session.Undo().IsSuccess.Should().BeTrue();
		session.Current.Steps[0].Should().Be(before);

		session.Redo().IsSuccess.Should().BeTrue();
		session.Current.Steps[0].Properties[new PropertyId("deep_value")].AsFloat().Should().Be(4444f);
	}

	[Fact]
	public void UpdateStepProperty_RangeFollowsActiveBranchVariant()
	{
		var registry = VariantBranchTestFixture.BuildRegistry();
		var session = BuildSession(registry);
		session.AppendStep(VariantBranchTestFixture.PressureActionId).IsSuccess.Should().BeTrue();

		session.UpdateStepProperty(0, VariantBranchTestFixture.SharedKey, "120").IsSuccess
			.Should().BeTrue("120 is within pressure_pa max 200000");
		session.UpdateStepProperty(0, VariantBranchTestFixture.SharedKey, "250000").IsSuccess
			.Should().BeFalse("250000 exceeds pressure_pa max 200000");

		session.UpdateStepForSelectorChange(
			0,
			VariantBranchTestFixture.PressureSelectorKey,
			"1",
			columnsToDrop: ["sensor_only"],
			columnsToSeed: [VariantBranchTestFixture.SharedKey]).IsSuccess.Should().BeTrue();

		session.UpdateStepProperty(0, VariantBranchTestFixture.SharedKey, "120").IsSuccess
			.Should().BeFalse("120 exceeds percent max 100");
		session.UpdateStepProperty(0, VariantBranchTestFixture.SharedKey, "80").IsSuccess
			.Should().BeTrue("80 is within percent range");
	}

	[Fact]
	public void UpdateStepProperty_InactiveMultiVariantSlot_ReturnsColumnNotActiveError()
	{
		var registry = VariantBranchTestFixture.BuildRegistry();
		var session = BuildSession(registry);
		session.AppendStep(VariantBranchTestFixture.PressureActionId).IsSuccess.Should().BeTrue();
		session.UpdateStepForSelectorChange(
			0,
			VariantBranchTestFixture.PressureSelectorKey,
			"3",
			columnsToDrop: [VariantBranchTestFixture.SharedKey, "sensor_only"],
			columnsToSeed: ["other_only"]).IsSuccess.Should().BeTrue();

		var result = session.UpdateStepProperty(0, VariantBranchTestFixture.SharedKey, "50");

		result.IsFailed.Should().BeTrue();
		var error = result.Errors.Should().ContainSingle().Which
			.Should().BeOfType<ColumnNotActiveError>().Which;
		error.Key.Should().Be(VariantBranchTestFixture.SharedKey);
		error.ActionName.Should().Be("Pressure test");
	}

	[Fact]
	public void PlcConverter_SerializesSharedKeyAsOneFloatSlot_AndLoadedStepValidatesByActiveBranch()
	{
		var registry = VariantBranchTestFixture.BuildRegistry();
		var action = registry.GetAction(VariantBranchTestFixture.PressureActionId).Value;
		var converter = new RecipeConverter(registry);
		var validator = new ImportedRecipeValidator(registry);

		var step = StepInitializer.Create(action, registry)
			.WithProperty(VariantBranchTestFixture.PressureSelectorKey, PropertyValue.FromInt(1))
			.WithProperty(VariantBranchTestFixture.SharedKey, PropertyValue.FromFloat(50f))
			.WithProperty("position_only", PropertyValue.FromFloat(11f))
			.WithProperty("sensor_only", PropertyValue.FromFloat(99f));

		var dataResult = converter.FromRecipe(new Recipe([step]));
		dataResult.IsSuccess.Should().BeTrue();
		var data = dataResult.Value;

		data.IntValues.Should().Equal(700, 1);
		var floatKeys = FloatSlotKeys(action, registry);
		data.FloatValues.Should().HaveCount(floatKeys.Count, "shared key occupies one union float slot");
		data.FloatValues[floatKeys.IndexOf(VariantBranchTestFixture.SharedKey)].Should().Be(50f);

		var loadedResult = converter.ToRecipe(data);
		loadedResult.IsSuccess.Should().BeTrue();
		var loadedStep = loadedResult.Value.Steps[0];
		loadedStep.Properties[_pressureId].AsFloat().Should().Be(50f);
		validator.Validate(new Recipe([loadedStep])).IsSuccess.Should().BeTrue();

		var wrongBranch = loadedStep.WithProperty(VariantBranchTestFixture.SharedKey, PropertyValue.FromFloat(150f));
		validator.Validate(new Recipe([wrongBranch])).IsFailed.Should().BeTrue("150 exceeds active percent branch");

		var branchTwo = wrongBranch.WithProperty(VariantBranchTestFixture.PressureSelectorKey, PropertyValue.FromInt(2));
		var validation = validator.Validate(new Recipe([branchTwo]));
		validation.IsSuccess.Should().BeTrue("150 is valid for pressure_pa branch and loaded step is not reseeded");
		loadedStep.Properties[_pressureId].AsFloat().Should().Be(50f);
	}

	private static List<string> FloatSlotKeys(ActionDefinition action, RecipeMetadataRegistry registry)
	{
		return
		[
			.. action.Properties
				.Where(property => PropertyTypeMapping.FromSystemType(
					registry.GetProperty(property.PropertyTypeId).Value.SystemType) == PropertyType.Float)
				.Select(property => property.Key)
		];
	}

	private static RecipeSession BuildSession(RecipeMetadataRegistry registry)
	{
		return new RecipeSession(
			new RecipeAnalyzer(registry),
			registry,
			new FormulaEvaluator(registry, NullLogger<FormulaEvaluator>.Instance),
			new ImportedRecipeValidator(registry),
			NullLogger<RecipeSession>.Instance);
	}
}
