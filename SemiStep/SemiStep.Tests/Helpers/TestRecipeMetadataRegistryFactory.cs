using SemiStep.Core.Configuration;
using SemiStep.Core.Plc.Configuration;
using SemiStep.Core.Recipes;

namespace SemiStep.Tests.Helpers;

/// <summary>Supplies <see cref="DefaultStringProperty"/>, since the registry requires one string property.</summary>
internal static class TestRecipeMetadataRegistryFactory
{
	public const int DefaultStringMaxLength = 32;

	public static Dictionary<string, PropertyTypeDefinition> DefaultStringProperty()
	{
		return new Dictionary<string, PropertyTypeDefinition>(StringComparer.OrdinalIgnoreCase)
		{
			["comment"] = TestPropertyTypeDefinitionBuilder.CreateString("comment", DefaultStringMaxLength)
		};
	}

	/// <summary>Wraps the given properties and optional actions, groups and columns into a registry.</summary>
	public static RecipeMetadataRegistry Build(
		IEnumerable<PropertyTypeDefinition> properties,
		Dictionary<int, ActionDefinition>? actions = null,
		Dictionary<string, GroupDefinition>? groups = null,
		Dictionary<string, GridColumnDefinition>? columns = null)
	{
		var propertyMap = new Dictionary<string, PropertyTypeDefinition>(StringComparer.OrdinalIgnoreCase);
		foreach (var property in properties)
		{
			propertyMap[property.Id] = property;
		}

		var config = new AppConfiguration(
			Properties: propertyMap,
			Columns: columns ?? [],
			Groups: groups ?? [],
			Actions: actions ?? [],
			GridStyle: GridStyleOptions.Default,
			PlcConfiguration: PlcConfiguration.Default,
			Ui: new AppUiOptions("ru"));

		return new RecipeMetadataRegistry(config);
	}
}
