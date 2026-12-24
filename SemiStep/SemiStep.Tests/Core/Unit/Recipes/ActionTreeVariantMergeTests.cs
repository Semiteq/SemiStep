using AwesomeAssertions;

using FluentResults;

using SemiStep.Core.Recipes;

using Xunit;

namespace SemiStep.Tests.Core.Unit.Recipes;

[Trait("Category", "Unit")]
[Trait("Component", "Config")]
[Trait("Area", "NestedActions")]
public sealed class ActionTreeVariantMergeTests
{
	[Fact]
	public void Resolve_TwoBranchesSameKey_MergesOneSlotAtFirstInsertionIndex()
	{
		var first = BuildSubaction(6001, "Position", Column("pressure_value", "percent", "50"));
		var second = BuildSubaction(6002, "Sensor", Column("pressure_value", "pressure_pa", "1000"));
		var root = BuildAction(
			600,
			"Pressure test",
			Column("before", "percent"),
			Selector("pressure_source", "enum", (1, 6001), (2, 6002)),
			Column("after", "time"));

		var result = Resolve([root, first, second]);

		result.IsSuccess.Should().BeTrue();
		var resolved = result.Value.Single();
		Keys(resolved).Should().Equal("before", "pressure_source", "pressure_value", "after");

		var slot = Property(resolved, "pressure_value");
		slot.Activation.Should().BeNull();
		slot.Targets.Should().BeNull();
		slot.GroupName.Should().BeNull();
		slot.PropertyTypeId.Should().Be("percent");
		slot.DefaultValue.Should().Be("50");

		slot.BranchVariants.Should().NotBeNull();
		var variants = slot.BranchVariants!;
		variants.Should().HaveCount(2);
		variants[0].Path.Should().Equal(new ActivationCondition("pressure_source", 1));
		variants[0].PropertyTypeId.Should().Be("percent");
		variants[0].DefaultValue.Should().Be("50");
		variants[1].Path.Should().Equal(new ActivationCondition("pressure_source", 2));
		variants[1].PropertyTypeId.Should().Be("pressure_pa");
		variants[1].DefaultValue.Should().Be("1000");
	}

	[Fact]
	public void Resolve_ThreeBranchesSameKey_MergesOneSlotWithThreePaths()
	{
		var one = BuildSubaction(7001, "One", Column("value", "percent", "10"));
		var two = BuildSubaction(7002, "Two", Column("value", "pressure_pa", "20"));
		var three = BuildSubaction(7003, "Three", Column("value", "percent", "30"));
		var root = BuildAction(
			700,
			"Root",
			Selector("mode", "enum", (1, 7001), (2, 7002), (3, 7003)),
			Column("tail", "time"));

		var result = Resolve([root, one, two, three]);

		result.IsSuccess.Should().BeTrue();
		var resolved = result.Value.Single();
		Keys(resolved).Should().Equal("mode", "value", "tail");

		var slot = Property(resolved, "value");
		slot.Activation.Should().BeNull();
		slot.BranchVariants.Should().NotBeNull();
		var variants = slot.BranchVariants!;
		variants.Should().HaveCount(3);
		variants.Select(variant => variant.DefaultValue).Should().Equal("10", "20", "30");
		variants[0].Path.Should().Equal(new ActivationCondition("mode", 1));
		variants[1].Path.Should().Equal(new ActivationCondition("mode", 2));
		variants[2].Path.Should().Equal(new ActivationCondition("mode", 3));
	}

	[Fact]
	public void Resolve_Depth2BranchesSameKey_StoresFullConditionChain()
	{
		var byPressure = BuildSubaction(4002, "By pressure", Column("shared", "percent", "50"));
		var bySensor = BuildSubaction(4003, "By sensor", Column("shared", "pressure_pa", "1000"));
		var chamber = BuildSubaction(
			4001,
			"Chamber",
			Selector("criterion", "enum", (1, 4002), (2, 4003)));
		var root = BuildAction(400, "Pump", Selector("destination", "enum", (1, 4001)));

		var result = Resolve([root, chamber, byPressure, bySensor]);

		result.IsSuccess.Should().BeTrue();
		var slot = Property(result.Value.Single(), "shared");
		slot.Activation.Should().BeNull();
		slot.BranchVariants.Should().HaveCount(2);
		slot.BranchVariants![0].Path.Should().Equal(
			new ActivationCondition("destination", 1),
			new ActivationCondition("criterion", 1));
		slot.BranchVariants[1].Path.Should().Equal(
			new ActivationCondition("destination", 1),
			new ActivationCondition("criterion", 2));
	}

	[Fact]
	public void Resolve_ThirdOccurrenceOverlappingNonFirstBranch_Fails()
	{
		var branchOne = BuildSubaction(8001, "One", Column("shared", "percent", "10"));
		var nested = BuildSubaction(8003, "Nested", Column("shared", "percent", "30"));
		var branchTwo = BuildSubaction(
			8002,
			"Two",
			Column("shared", "percent", "20"),
			Selector("inner", "enum", (1, 8003)));
		var root = BuildAction(800, "Root", Selector("mode", "enum", (1, 8001), (2, 8002)));

		var result = Resolve([root, branchOne, branchTwo, nested]);

		result.IsFailed.Should().BeTrue();
		result.Errors.Should().Contain(e =>
			e.Message.Contains("more than one selector condition", StringComparison.OrdinalIgnoreCase)
			&& e.Message.Contains("shared", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void Resolve_ThirdOccurrenceDuplicateOnNonFirstPathWithDifferentDefault_Fails()
	{
		var branchOne = BuildSubaction(8101, "One", Column("shared", "percent", "10"));
		var branchTwo = BuildSubaction(
			8102,
			"Two",
			Column("shared", "percent", "20"),
			Column("shared", "percent", "99"));
		var root = BuildAction(810, "Root", Selector("mode", "enum", (1, 8101), (2, 8102)));

		var result = Resolve([root, branchOne, branchTwo]);

		result.IsFailed.Should().BeTrue();
		result.Errors.Should().Contain(e =>
			e.Message.Contains("ambiguous", StringComparison.OrdinalIgnoreCase)
			&& e.Message.Contains("shared", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void Resolve_IdenticalDuplicateOnNonFirstPath_Dedupes()
	{
		var branchOne = BuildSubaction(8201, "One", Column("shared", "percent", "10"));
		var branchTwo = BuildSubaction(
			8202,
			"Two",
			Column("shared", "percent", "20"),
			Column("shared", "percent", "20"));
		var root = BuildAction(820, "Root", Selector("mode", "enum", (1, 8201), (2, 8202)));

		var result = Resolve([root, branchOne, branchTwo]);

		result.IsSuccess.Should().BeTrue();
		Property(result.Value.Single(), "shared").BranchVariants.Should().HaveCount(2);
	}

	[Theory]
	[InlineData("percent", "int_type")]
	[InlineData("percent", "string")]
	public void Resolve_DifferentMappedSystemTypeOnDisjointPaths_Fails(
		string firstTypeId,
		string secondTypeId)
	{
		var one = BuildSubaction(8301, "One", Column("shared", firstTypeId));
		var two = BuildSubaction(8302, "Two", Column("shared", secondTypeId));
		var root = BuildAction(830, "Root", Selector("mode", "enum", (1, 8301), (2, 8302)));

		var result = Resolve([root, one, two]);

		result.IsFailed.Should().BeTrue();
		result.Errors.Should().Contain(e =>
			e.Message.Contains("conflicting property types", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void Resolve_FloatAliasSystemTypeOnDisjointPaths_Merges()
	{
		var one = BuildSubaction(8351, "One", Column("shared", "percent", "1"));
		var two = BuildSubaction(8352, "Two", Column("shared", "double_alias", "2"));
		var root = BuildAction(835, "Root", Selector("mode", "enum", (1, 8351), (2, 8352)));

		var result = Resolve([root, one, two]);

		result.IsSuccess.Should().BeTrue();
		Property(result.Value.Single(), "shared").BranchVariants.Should().HaveCount(2);
	}

	[Fact]
	public void Resolve_IntVariantsOnDisjointPaths_MergesAndResolvesActiveVariant()
	{
		var one = BuildSubaction(8361, "One", Column("count", "int_type", "3"));
		var two = BuildSubaction(8362, "Two", Column("count", "int_mode", "9"));
		var root = BuildAction(836, "Root", Selector("mode", "enum", (1, 8361), (2, 8362)));

		var result = Resolve([root, one, two]);

		result.IsSuccess.Should().BeTrue();
		var slot = Property(result.Value.Single(), "count");
		slot.BranchVariants.Should().HaveCount(2);
		var properties = new Dictionary<PropertyId, PropertyValue>
		{
			[new PropertyId("mode")] = PropertyValue.FromInt(2)
		};
		var effective = EffectiveActionPropertyResolver.Resolve(slot, properties);
		effective.IsActive.Should().BeTrue();
		effective.PropertyTypeId.Should().Be("int_mode");
		effective.DefaultValue.Should().Be("9");
	}

	[Fact]
	public void Resolve_SamePathDifferentPropertyType_FailsNamingBothTypes()
	{
		var root = BuildAction(
			837,
			"Root",
			Column("shared", "percent", "1"),
			Column("shared", "pressure_pa", "2"));

		var result = Resolve([root]);

		result.IsFailed.Should().BeTrue();
		result.Errors.Should().Contain(error =>
			error.Message.Contains("conflicting property types", StringComparison.OrdinalIgnoreCase)
			&& error.Message.Contains("percent", StringComparison.OrdinalIgnoreCase)
			&& error.Message.Contains("pressure_pa", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void Resolve_SamePathDifferentGroup_Fails()
	{
		var root = BuildAction(
			838,
			"Root",
			Column("shared", "percent", "1", "group_a"),
			Column("shared", "percent", "1", "group_b"));

		var result = Resolve([root]);

		result.IsFailed.Should().BeTrue();
		result.Errors.Should().Contain(error =>
			error.Message.Contains("ambiguous", StringComparison.OrdinalIgnoreCase)
			&& error.Message.Contains("shared", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void Resolve_OverlappingDifferentTypes_MessageNamesBothTypes()
	{
		var one = BuildSubaction(8391, "One", Column("shared", "percent", "1"));
		var two = BuildSubaction(8392, "Two", Column("shared", "pressure_pa", "2"));
		var root = BuildAction(
			839,
			"Root",
			Selector("mode_a", "enum", (1, 8391)),
			Selector("mode_b", "enum", (1, 8392)));

		var result = Resolve([root, one, two]);

		result.IsFailed.Should().BeTrue();
		result.Errors.Should().Contain(error =>
			error.Message.Contains("conflicting property types", StringComparison.OrdinalIgnoreCase)
			&& error.Message.Contains("percent", StringComparison.OrdinalIgnoreCase)
			&& error.Message.Contains("pressure_pa", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void Resolve_StringVariantOnDisjointPaths_Fails()
	{
		var one = BuildSubaction(8401, "One", Column("shared", "string", "a"));
		var two = BuildSubaction(8402, "Two", Column("shared", "string", "b"));
		var root = BuildAction(840, "Root", Selector("mode", "enum", (1, 8401), (2, 8402)));

		var result = Resolve([root, one, two]);

		result.IsFailed.Should().BeTrue();
		result.Errors.Should().Contain(e =>
			e.Message.Contains("system_type", StringComparison.OrdinalIgnoreCase)
			&& e.Message.Contains("shared", StringComparison.OrdinalIgnoreCase));
	}

	[Theory]
	[InlineData(true, false)]
	[InlineData(false, true)]
	[InlineData(true, true)]
	public void Resolve_GroupNameOnSharedVariant_Fails(bool groupOnFirst, bool groupOnSecond)
	{
		var one = BuildSubaction(
			8501,
			"One",
			Column("shared", "percent", "1", groupOnFirst ? "group_a" : null));
		var two = BuildSubaction(
			8502,
			"Two",
			Column("shared", "percent", "2", groupOnSecond ? "group_a" : null));
		var root = BuildAction(850, "Root", Selector("mode", "enum", (1, 8501), (2, 8502)));

		var result = Resolve([root, one, two]);

		result.IsFailed.Should().BeTrue();
		result.Errors.Should().Contain(e => e.Message.Contains("group_name", StringComparison.OrdinalIgnoreCase));
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void Resolve_UnconditionalRootPlusBranchSameKey_Fails(bool rootDeclaredFirst)
	{
		var sub = BuildSubaction(8601, "Branch", Column("shared", "percent", "1"));
		var root = rootDeclaredFirst
			? BuildAction(
				860,
				"Root",
				Column("shared", "percent", "1"),
				Selector("mode", "enum", (1, 8601)))
			: BuildAction(
				860,
				"Root",
				Selector("mode", "enum", (1, 8601)),
				Column("shared", "percent", "1"));

		var result = Resolve([root, sub]);

		result.IsFailed.Should().BeTrue();
		result.Errors.Should().Contain(e =>
			e.Message.Contains("more than one selector condition", StringComparison.OrdinalIgnoreCase)
			&& e.Message.Contains("shared", StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void Resolve_DisjointSameTypeDifferentDefaults_AllowsMerge()
	{
		var one = BuildSubaction(8701, "One", Column("value", "percent", "50"));
		var two = BuildSubaction(8702, "Two", Column("value", "percent", "100"));
		var root = BuildAction(870, "Root", Selector("mode", "enum", (1, 8701), (2, 8702)));

		var result = Resolve([root, one, two]);

		result.IsSuccess.Should().BeTrue();
		var slot = Property(result.Value.Single(), "value");
		slot.DefaultValue.Should().Be("50");
		slot.BranchVariants.Should().HaveCount(2);
		slot.BranchVariants!.Select(variant => variant.DefaultValue).Should().Equal("50", "100");
	}

	private static Result<IReadOnlyList<ActionDefinition>> Resolve(IReadOnlyCollection<ActionDefinition> actions)
	{
		return ActionTreeResolver.Resolve(actions, TestProperties());
	}

	private static IReadOnlyDictionary<string, PropertyTypeDefinition> TestProperties()
	{
		return new Dictionary<string, PropertyTypeDefinition>(StringComparer.OrdinalIgnoreCase)
		{
			["percent"] = Numeric("percent", "float"),
			["pressure_pa"] = Numeric("pressure_pa", "float"),
			["double_alias"] = Numeric("double_alias", "double"),
			["int_type"] = Numeric("int_type", "int"),
			["int_mode"] = Numeric("int_mode", "int"),
			["enum"] = Numeric("enum", "int"),
			["time"] = Numeric("time", "float"),
			["string"] = new("string", "string", "numeric", null, null, null, 64)
		};
	}

	private static PropertyTypeDefinition Numeric(string id, string systemType)
	{
		return new PropertyTypeDefinition(id, systemType, "numeric", null, null, null, null);
	}

	private static IReadOnlyList<string> Keys(ActionDefinition action)
	{
		return [.. action.Properties.Select(property => property.Key)];
	}

	private static ActionPropertyDefinition Property(ActionDefinition action, string key)
	{
		return action.Properties.Single(property => property.Key == key);
	}

	private static ActionPropertyDefinition Column(
		string key,
		string propertyTypeId,
		string? defaultValue = null,
		string? groupName = null)
	{
		return new ActionPropertyDefinition(key, groupName, propertyTypeId, defaultValue);
	}

	private static ActionPropertyDefinition Selector(
		string key,
		string propertyTypeId,
		params (int Value, int TargetId)[] targets)
	{
		var map = targets.ToDictionary(target => target.Value, target => target.TargetId);
		return new ActionPropertyDefinition(key, "selector_group", propertyTypeId, null, map);
	}

	private static ActionDefinition BuildAction(int id, string uiName, params ActionPropertyDefinition[] columns)
	{
		return new ActionDefinition(id, uiName, DeployDuration.LongLasting, columns, null, ActionRole.Action);
	}

	private static ActionDefinition BuildSubaction(int id, string uiName, params ActionPropertyDefinition[] columns)
	{
		return new ActionDefinition(id, uiName, DeployDuration.LongLasting, columns, null, ActionRole.Subaction);
	}
}
