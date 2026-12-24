using AwesomeAssertions;

using Microsoft.Extensions.Logging.Abstractions;

using SemiStep.Core.Configuration;
using SemiStep.Core.Configuration.Facade;
using SemiStep.Core.Plc.S7.Serialization;
using SemiStep.Core.Recipes;
using SemiStep.Core.Recipes.Analysis;
using SemiStep.Core.Recipes.Formulas;
using SemiStep.Core.Recipes.Helpers;
using SemiStep.Core.Recipes.Import;
using SemiStep.Tests.Helpers;

using Xunit;

namespace SemiStep.Tests.Config.Integration.NestedActions;

/// <summary>
/// End-to-end checks of shipped <c>ConfigFiles/RIE</c> pressure test action 600: one shared
/// <c>pressure_value</c> slot switches between percent (branch 1) and pressure_pa (branch 2).
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "Config")]
[Trait("Area", "NestedActions")]
public sealed class RiePressureVariantConfigTests
{
	private const int PressureTestActionId = 600;
	private const string SelectorKey = "pressure_source";
	private const string SharedKey = "pressure_value";

	private static readonly PropertyId _selectorId = new(SelectorKey);
	private static readonly PropertyId _sharedId = new(SharedKey);

	[Fact]
	public async Task PressureAction_ResolvedUnion_HasOneSharedSlotWithTwoVariantsAndCleanDropdown()
	{
		var (registry, _) = await LoadRieAsync();
		var action = registry.GetAction(PressureTestActionId).Value;

		action.UiName.Should().Be("\u0422\u0435\u0441\u0442 \u0434\u0430\u0432\u043b\u0435\u043d\u0438\u044f");
		action.Properties.Select(property => property.Key)
			.Should().Equal(SelectorKey, SharedKey, "step_duration", "comment");

		var sharedSlots = action.Properties.Where(property => property.Key == SharedKey).ToList();
		sharedSlots.Should().ContainSingle();
		var shared = sharedSlots[0];
		shared.Activation.Should().BeNull();
		shared.Targets.Should().BeNull();
		shared.GroupName.Should().BeNull();
		shared.PropertyTypeId.Should().Be("percent");
		shared.BranchVariants.Should().NotBeNull().And.HaveCount(2);

		var variants = shared.BranchVariants!;
		variants[0].Path.Should().Equal(new ActivationCondition(SelectorKey, 1));
		variants[0].PropertyTypeId.Should().Be("percent");
		variants[0].DefaultValue.Should().Be("50");
		variants[1].Path.Should().Equal(new ActivationCondition(SelectorKey, 2));
		variants[1].PropertyTypeId.Should().Be("pressure_pa");
		variants[1].DefaultValue.Should().Be("1000");

		var dropdown = registry.GetAllActions().ToList();
		dropdown.Select(item => item.Id).Should().Contain(PressureTestActionId);
		dropdown.Should().NotContain(item => item.Id == 6001 || item.Id == 6002);
	}

	[Fact]
	public async Task EtchAction300_ColumnOrder_StaysUnchanged()
	{
		var (registry, _) = await LoadRieAsync();

		registry.GetAction(300).Value.Properties.Select(property => property.Key).Should().Equal(
			"ar", "o2", "n2", "sf6", "cf4", "cl2", "he",
			"gate_mode", "gate_setpoint",
			"icp_power", "icp_match", "icp_load", "icp_tune",
			"rie_power", "rie_match", "rie_load", "rie_tune",
			"step_duration", "comment");
	}

	[Fact]
	public async Task FreshStep_SeedsBranchOneDefaultsAndSerializesToOneSharedFloatSlot()
	{
		var (registry, _) = await LoadRieAsync();
		var action = registry.GetAction(PressureTestActionId).Value;
		var step = StepInitializer.Create(action, registry);

		step.Properties[_selectorId].AsInt().Should().Be(1);
		step.Properties[_sharedId].AsFloat().Should().Be(50f);
		step.Properties[new PropertyId("step_duration")].AsFloat().Should().Be(10f);

		var data = new RecipeConverter(registry).FromRecipe(new Recipe([step])).Value;

		data.IntValues.Should().Equal(600, 1);
		data.FloatValues.Should().Equal(50f, 10f);
		data.StringValues.Should().Equal("");
		action.Properties.Count(property => property.Key == SharedKey).Should().Be(1);
	}

	[Fact]
	public async Task SelectorSwitch_ViaRecipeSession_ReseedsPressureDefaultAndUndoRestoresPercentDefault()
	{
		var (registry, _) = await LoadRieAsync();
		var session = BuildSession(registry);
		session.AppendStep(PressureTestActionId).IsSuccess.Should().BeTrue();
		var before = session.Current.Steps[0];
		before.Properties[_sharedId].AsFloat().Should().Be(50f);
		session.UpdateStepProperty(0, SharedKey, "5000").IsSuccess
			.Should().BeFalse("5000 exceeds branch 1 percent max 100");

		var action = registry.GetAction(PressureTestActionId).Value;
		session.UpdateStepForSelectorChange(0, SelectorKey, "2", [], [SharedKey]).IsSuccess.Should().BeTrue();

		var switched = session.Current.Steps[0];
		switched.Properties[_selectorId].AsInt().Should().Be(2);
		switched.Properties[_sharedId].AsFloat().Should().Be(1000f);
		ActiveColumnSetResolver.Resolve(action, switched).Should().Contain(SharedKey);
		var sharedSlot = action.FindProperty(SharedKey).Value;
		var effective = EffectiveActionPropertyResolver.Resolve(sharedSlot, switched.Properties);
		effective.IsActive.Should().BeTrue();
		effective.PropertyTypeId.Should().Be("pressure_pa");
		registry.GetProperty(effective.PropertyTypeId).Value.Units.Should().Be("\u041f\u0430");

		session.UpdateStepProperty(0, SharedKey, "5000").IsSuccess
			.Should().BeTrue("5000 is within branch 2 pressure_pa range");
		session.Undo().IsSuccess.Should().BeTrue();
		session.Current.Steps[0].Properties[_sharedId].AsFloat().Should().Be(1000f);
		session.Undo().IsSuccess.Should().BeTrue();
		session.Current.Steps[0].Should().Be(before);
		session.Current.Steps[0].Properties[_sharedId].AsFloat().Should().Be(50f);
		session.Current.Steps[0].Properties[_selectorId].AsInt().Should().Be(1);
	}

	[Fact]
	public async Task BranchTwoStep_CsvRoundtripAndLoadAsCurrentValidated_Preserves5000()
	{
		var (registry, config) = await LoadRieAsync();
		var serializer = new CsvFileSerializer(registry, new CsvRowConverter(registry, config));
		var action = registry.GetAction(PressureTestActionId).Value;
		var branchTwoStep = StepInitializer.Create(action, registry)
			.WithProperty(SelectorKey, PropertyValue.FromInt(2))
			.WithProperty(SharedKey, PropertyValue.FromFloat(5000f));

		var csv = serializer.Serialize(new Recipe([branchTwoStep]));
		var deserialized = serializer.Deserialize(csv);

		deserialized.IsSuccess.Should().BeTrue(string.Join("; ", deserialized.Errors.Select(error => error.Message)));
		deserialized.Value.Steps[0].Properties[_sharedId].AsFloat().Should().Be(5000f);

		var session = BuildSession(registry);
		session.LoadAsCurrentValidated(deserialized.Value).IsSuccess.Should().BeTrue();
		session.Current.Steps[0].Properties[_selectorId].AsInt().Should().Be(2);
		session.Current.Steps[0].Properties[_sharedId].AsFloat().Should().Be(5000f);
	}

	[Fact]
	public async Task EtchAction300_ManualBranchStep_CsvRoundtripPreservesCapacitorColumns()
	{
		var (registry, config) = await LoadRieAsync();
		var serializer = new CsvFileSerializer(registry, new CsvRowConverter(registry, config));
		var etch = registry.GetAction(300).Value;
		var manualStep = StepInitializer.Create(etch, registry)
			.WithProperty("icp_match", PropertyValue.FromInt(2))
			.WithProperty("rie_match", PropertyValue.FromInt(2))
			.WithProperty("icp_load", PropertyValue.FromFloat(42f))
			.WithProperty("icp_tune", PropertyValue.FromFloat(43f))
			.WithProperty("rie_load", PropertyValue.FromFloat(44f))
			.WithProperty("rie_tune", PropertyValue.FromFloat(45f));

		var deserialized = serializer.Deserialize(serializer.Serialize(new Recipe([manualStep])));

		deserialized.IsSuccess.Should().BeTrue(string.Join("; ", deserialized.Errors.Select(error => error.Message)));
		var roundtripped = deserialized.Value.Steps[0];
		roundtripped.Properties[new PropertyId("icp_load")].AsFloat().Should().Be(42f);
		roundtripped.Properties[new PropertyId("icp_tune")].AsFloat().Should().Be(43f);
		roundtripped.Properties[new PropertyId("rie_load")].AsFloat().Should().Be(44f);
		roundtripped.Properties[new PropertyId("rie_tune")].AsFloat().Should().Be(45f);

		BuildSession(registry).LoadAsCurrentValidated(deserialized.Value).IsSuccess.Should().BeTrue();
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

	private static async Task<(RecipeMetadataRegistry Registry, AppConfiguration Config)> LoadRieAsync()
	{
		var result = await ConfigFacade.LoadAndValidateAsync(ShippedConfigLocator.GetConfigDirectory("RIE"));
		result.IsSuccess.Should().BeTrue(result.IsFailed
			? string.Join("; ", result.Errors.Select(error => error.Message))
			: string.Empty);

		return (new RecipeMetadataRegistry(result.Value), result.Value);
	}
}
