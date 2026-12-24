using AwesomeAssertions;

using SemiStep.Core.Recipes;

using Xunit;

namespace SemiStep.Tests.Core.Unit.Recipes;

[Trait("Component", "Core")]
[Trait("Area", "NestedActions")]
[Trait("Category", "Unit")]
public sealed class EffectiveActionPropertyResolverTests
{
	[Fact]
	public void Resolve_UnbranchedWithoutActivation_IsActiveWithOuterFieldsAndNoVariant()
	{
		var column = new ActionPropertyDefinition("step_duration", null, "time", "10");

		var effective = EffectiveActionPropertyResolver.Resolve(column, Properties());

		effective.IsActive.Should().BeTrue();
		effective.PropertyTypeId.Should().Be("time");
		effective.GroupName.Should().BeNull();
		effective.DefaultValue.Should().Be("10");
		effective.Variant.Should().BeNull();
	}

	[Fact]
	public void Resolve_UnbranchedEmptyActivationAndEmptyBranchVariants_AreTreatedAsUnbranched()
	{
		var column = new ActionPropertyDefinition(
			"step_duration",
			null,
			"time",
			"10",
			Activation: [],
			BranchVariants: []);

		var effective = EffectiveActionPropertyResolver.Resolve(column, Properties());

		effective.IsActive.Should().BeTrue();
		effective.PropertyTypeId.Should().Be("time");
		effective.DefaultValue.Should().Be("10");
		effective.Variant.Should().BeNull();
	}

	[Theory]
	[InlineData(2, true)]
	[InlineData(1, false)]
	[InlineData(0, false)]
	public void Resolve_UnbranchedWithActivation_MatchesSelectorIntValue(int selectorValue, bool expectedActive)
	{
		var column = new ActionPropertyDefinition(
			"icp_load",
			null,
			"percent",
			"50",
			Activation: [new ActivationCondition("icp_match", 2)]);

		var effective = EffectiveActionPropertyResolver.Resolve(
			column,
			Properties(("icp_match", PropertyValue.FromInt(selectorValue))));

		effective.IsActive.Should().Be(expectedActive);
		effective.PropertyTypeId.Should().Be("percent");
		effective.DefaultValue.Should().Be("50");
		effective.Variant.Should().BeNull();
	}

	[Fact]
	public void Resolve_UnbranchedSelectorMissingOrNonInt_IsInactiveLikeLegacyPredicate()
	{
		var column = new ActionPropertyDefinition(
			"icp_load",
			null,
			"percent",
			"50",
			Activation: [new ActivationCondition("icp_match", 2)]);

		var missing = EffectiveActionPropertyResolver.Resolve(column, Properties());
		var wrongType = EffectiveActionPropertyResolver.Resolve(
			column,
			Properties(("icp_match", PropertyValue.FromFloat(2f))));

		missing.IsActive.Should().BeFalse();
		wrongType.IsActive.Should().BeFalse();
	}

	[Fact]
	public void Resolve_VariantSlot_ReturnsMatchingVariantMetadataForEachSelectorValue()
	{
		var column = SharedPressureColumn();

		var position = EffectiveActionPropertyResolver.Resolve(
			column,
			Properties(("pressure_source", PropertyValue.FromInt(1))));
		var sensor = EffectiveActionPropertyResolver.Resolve(
			column,
			Properties(("pressure_source", PropertyValue.FromInt(2))));

		position.IsActive.Should().BeTrue();
		position.PropertyTypeId.Should().Be("percent");
		position.DefaultValue.Should().Be("50");
		position.GroupName.Should().BeNull();
		position.Variant.Should().BeSameAs(column.BranchVariants![0]);

		sensor.IsActive.Should().BeTrue();
		sensor.PropertyTypeId.Should().Be("pressure_pa");
		sensor.DefaultValue.Should().Be("1000");
		sensor.Variant.Should().BeSameAs(column.BranchVariants[1]);
	}

	[Fact]
	public void Resolve_VariantSlot_Depth2ChainMatchesOnlyOnFullPath()
	{
		var byPosition = new ActionPropertyVariant(
			[new ActivationCondition("source", 1), new ActivationCondition("mode", 10)],
			"percent",
			"50");
		var bySensor = new ActionPropertyVariant(
			[new ActivationCondition("source", 1), new ActivationCondition("mode", 20)],
			"pressure_pa",
			"1000");
		var column = new ActionPropertyDefinition(
			"pressure_value",
			null,
			"percent",
			"50",
			BranchVariants: [byPosition, bySensor]);

		var first = EffectiveActionPropertyResolver.Resolve(
			column,
			Properties(("source", PropertyValue.FromInt(1)), ("mode", PropertyValue.FromInt(10))));
		var second = EffectiveActionPropertyResolver.Resolve(
			column,
			Properties(("source", PropertyValue.FromInt(1)), ("mode", PropertyValue.FromInt(20))));
		var prefixOnly = EffectiveActionPropertyResolver.Resolve(
			column,
			Properties(("source", PropertyValue.FromInt(1)), ("mode", PropertyValue.FromInt(99))));
		var wrongOuter = EffectiveActionPropertyResolver.Resolve(
			column,
			Properties(("source", PropertyValue.FromInt(2)), ("mode", PropertyValue.FromInt(10))));

		first.IsActive.Should().BeTrue();
		first.Variant.Should().BeSameAs(byPosition);
		second.IsActive.Should().BeTrue();
		second.Variant.Should().BeSameAs(bySensor);
		prefixOnly.IsActive.Should().BeFalse();
		prefixOnly.Variant.Should().BeNull();
		wrongOuter.IsActive.Should().BeFalse();
		wrongOuter.Variant.Should().BeNull();
	}

	[Fact]
	public void Resolve_VariantSlot_NoMatchReturnsInactiveWithOuterFallbackFields()
	{
		var column = new ActionPropertyDefinition(
			"pressure_value",
			null,
			"percent",
			"50",
			BranchVariants:
			[
				new ActionPropertyVariant([new ActivationCondition("pressure_source", 1)], "pressure_pa", "1000")
			]);

		var effective = EffectiveActionPropertyResolver.Resolve(
			column,
			Properties(("pressure_source", PropertyValue.FromInt(3))));

		effective.IsActive.Should().BeFalse();
		effective.PropertyTypeId.Should().Be("percent");
		effective.GroupName.Should().BeNull();
		effective.DefaultValue.Should().Be("50");
		effective.Variant.Should().BeNull();
	}

	[Fact]
	public void Resolve_VariantSlot_MultipleMatchingVariantsAreNotUniqueAndReturnInactive()
	{
		var path = new[] { new ActivationCondition("source", 1) };
		var column = new ActionPropertyDefinition(
			"pressure_value",
			null,
			"percent",
			"50",
			BranchVariants:
			[
				new ActionPropertyVariant(path, "percent", "50"),
				new ActionPropertyVariant(path, "pressure_pa", "1000")
			]);

		var effective = EffectiveActionPropertyResolver.Resolve(
			column,
			Properties(("source", PropertyValue.FromInt(1))));

		effective.IsActive.Should().BeFalse();
		effective.Variant.Should().BeNull();
	}

	[Fact]
	public void GetAllPropertyTypeIds_Unbranched_ReturnsOnlySlotPropertyTypeId()
	{
		var column = new ActionPropertyDefinition(
			"pressure_value",
			null,
			"percent",
			"50",
			Activation: [new ActivationCondition("source", 1)]);

		EffectiveActionPropertyResolver.GetAllPropertyTypeIds(column).Should().Equal("percent");
	}

	[Fact]
	public void GetAllPropertyTypeIds_VariantSlot_ReturnsDistinctSlotAndVariantPropertyTypeIds()
	{
		var column = new ActionPropertyDefinition(
			"pressure_value",
			null,
			"float_fallback",
			null,
			BranchVariants:
			[
				new ActionPropertyVariant([new ActivationCondition("source", 1)], "percent", "50"),
				new ActionPropertyVariant([new ActivationCondition("source", 2)], "pressure_pa", "1000"),
				new ActionPropertyVariant([new ActivationCondition("source", 3)], "percent", "25")
			]);

		EffectiveActionPropertyResolver.GetAllPropertyTypeIds(column)
			.Should().Equal("float_fallback", "percent", "pressure_pa");
	}

	private static ActionPropertyDefinition SharedPressureColumn()
	{
		return new ActionPropertyDefinition(
			"pressure_value",
			null,
			"percent",
			"50",
			BranchVariants:
			[
				new ActionPropertyVariant([new ActivationCondition("pressure_source", 1)], "percent", "50"),
				new ActionPropertyVariant([new ActivationCondition("pressure_source", 2)], "pressure_pa", "1000")
			]);
	}

	private static Dictionary<PropertyId, PropertyValue> Properties(
		params (string Key, PropertyValue Value)[] entries)
	{
		var properties = new Dictionary<PropertyId, PropertyValue>();
		foreach (var (key, value) in entries)
		{
			properties[new PropertyId(key)] = value;
		}

		return properties;
	}
}
