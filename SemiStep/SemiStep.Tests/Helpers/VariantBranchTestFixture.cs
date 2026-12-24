using SemiStep.Core.Configuration;
using SemiStep.Core.Plc.Configuration;
using SemiStep.Core.Recipes;

namespace SemiStep.Tests.Helpers;

internal static class VariantBranchTestFixture
{
	public const int PressureActionId = 700;
	public const int MinKeyActionId = 701;
	public const int Depth2ActionId = 702;

	public const string PressureSelectorKey = "pressure_source";
	public const string SharedKey = "pressure_value";

	public static RecipeMetadataRegistry BuildRegistry()
	{
		return new RecipeMetadataRegistry(BuildConfiguration());
	}

	public static AppConfiguration BuildConfiguration()
	{
		var properties = new Dictionary<string, PropertyTypeDefinition>(StringComparer.OrdinalIgnoreCase)
		{
			["enum"] = new("enum", "int", "numeric", null, 0, 100, null),
			["percent"] = new("percent", "float", "numeric", "%", 0, 100, null),
			["pressure_pa"] = new("pressure_pa", "float", "numeric", "Pa", 0, 200000, null),
			["comment"] = new("comment", "string", "text", null, null, null, 64)
		};

		var groups = new Dictionary<string, GroupDefinition>
		{
			["pressure_group"] = new(
				"pressure_group",
				new Dictionary<int, string> { [1] = "Position", [2] = "Sensor", [3] = "Other" })
		};

		var columns = new Dictionary<string, GridColumnDefinition>
		{
			["action"] = new("action", "action_combo_box", "Action", "enum", false, true),
			["pressure_value"] = new(SharedKey, "property_field", "Pressure", "percent", false, true),
			[PressureSelectorKey] = new(PressureSelectorKey, "action_target_combo_box", "Source", "enum", false, true),
			["comment"] = new("comment", "property_field", "Comment", "comment", false, true)
		};

		var actions = new Dictionary<int, ActionDefinition>
		{
			[PressureActionId] = Action(
				PressureActionId,
				"Pressure test",
				Selector(PressureSelectorKey, "2", (1, 7001), (2, 7002), (3, 7003)),
				Column("comment", "comment")),
			[7001] = Subaction(
				7001,
				"Position",
				new ActionPropertyDefinition(SharedKey, null, "percent", "50"),
				new ActionPropertyDefinition("position_only", null, "percent", "11")),
			[7002] = Subaction(
				7002,
				"Sensor",
				new ActionPropertyDefinition(SharedKey, null, "pressure_pa", "1000"),
				new ActionPropertyDefinition("sensor_only", null, "pressure_pa", "2000")),
			[7003] = Subaction(
				7003,
				"Other",
				new ActionPropertyDefinition("other_only", null, "percent", "7")),
			[MinKeyActionId] = Action(
				MinKeyActionId,
				"Min key pressure",
				Selector("min_source", null, (1, 7101), (2, 7102))),
			[7101] = Subaction(
				7101,
				"Min position",
				new ActionPropertyDefinition(SharedKey, null, "percent", "50")),
			[7102] = Subaction(
				7102,
				"Min sensor",
				new ActionPropertyDefinition(SharedKey, null, "pressure_pa", "1000")),
			[Depth2ActionId] = Action(
				Depth2ActionId,
				"Depth2 root",
				Selector("outer_mode", "2", (1, 7201), (2, 7202))),
			[7201] = Subaction(
				7201,
				"Outer one",
				Selector("inner_mode", "2", (1, 7301), (2, 7302))),
			[7202] = Subaction(
				7202,
				"Outer two",
				new ActionPropertyDefinition("other_outer", null, "percent", "12")),
			[7301] = Subaction(
				7301,
				"Inner one",
				new ActionPropertyDefinition("deep_value", null, "percent", "25"),
				new ActionPropertyDefinition("deep_only", null, "percent", "33")),
			[7302] = Subaction(
				7302,
				"Inner two",
				new ActionPropertyDefinition("deep_value", null, "pressure_pa", "4444"),
				new ActionPropertyDefinition("deep_other", null, "pressure_pa", "55"))
		};

		return new AppConfiguration(
			properties,
			columns,
			groups,
			actions,
			GridStyleOptions.Default,
			PlcConfiguration.Default,
			new AppUiOptions("ru"));
	}

	private static ActionDefinition Action(int id, string uiName, params ActionPropertyDefinition[] columns)
	{
		return new ActionDefinition(id, uiName, DeployDuration.LongLasting, columns, null, ActionRole.Action);
	}

	private static ActionDefinition Subaction(int id, string uiName, params ActionPropertyDefinition[] columns)
	{
		return new ActionDefinition(id, uiName, DeployDuration.LongLasting, columns, null, ActionRole.Subaction);
	}

	private static ActionPropertyDefinition Column(string key, string propertyTypeId)
	{
		return new ActionPropertyDefinition(key, null, propertyTypeId, null);
	}

	private static ActionPropertyDefinition Selector(
		string key,
		string? defaultValue,
		params (int Value, int TargetId)[] targets)
	{
		var map = targets.ToDictionary(target => target.Value, target => target.TargetId);
		return new ActionPropertyDefinition(key, "pressure_group", "enum", defaultValue, map);
	}
}
