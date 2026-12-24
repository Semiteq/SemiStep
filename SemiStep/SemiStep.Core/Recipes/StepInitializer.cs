using System.Collections.Immutable;
using System.Globalization;

namespace SemiStep.Core.Recipes;

public static class StepInitializer
{
	internal static Step Create(
		ActionDefinition action,
		RecipeMetadataRegistry recipeMetadataRegistry)
	{
		// Inactive columns stay absent so PLC serialization writes 0/empty.
		var properties = ImmutableDictionary<PropertyId, PropertyValue>.Empty;

		var alwaysActive = action.Properties
			.Where(column => column.BranchVariants is not { Count: > 0 }
				&& (column.Activation is null || column.Activation.Count == 0));
		foreach (var column in alwaysActive)
		{
			properties = properties.SetItem(
				new PropertyId(column.Key),
				ResolveDefaultValue(column, recipeMetadataRegistry));
		}

		properties = SeedMissingSelectorDependentColumns(action, properties, recipeMetadataRegistry);

		return new Step(action.Id, properties);
	}

	internal static ImmutableDictionary<PropertyId, PropertyValue> SeedMissingSelectorDependentColumns(
		ActionDefinition action,
		ImmutableDictionary<PropertyId, PropertyValue> properties,
		RecipeMetadataRegistry recipeMetadataRegistry)
	{
		for (var pass = 0; pass < action.Properties.Count; pass++)
		{
			var snapshot = properties;
			var addedThisPass = false;

			foreach (var column in action.Properties)
			{
				var isSelectorDependent = column.BranchVariants is { Count: > 0 }
					|| column.Activation is { Count: > 0 };
				if (!isSelectorDependent)
				{
					continue;
				}

				var propertyId = new PropertyId(column.Key);
				if (snapshot.ContainsKey(propertyId))
				{
					continue;
				}

				var effective = EffectiveActionPropertyResolver.Resolve(column, snapshot);
				if (!effective.IsActive)
				{
					continue;
				}

				properties = properties.SetItem(
					propertyId,
					ResolveDefaultValue(
						effective.PropertyTypeId,
						effective.DefaultValue,
						effective.GroupName,
						recipeMetadataRegistry));
				addedThisPass = true;
			}

			if (!addedThisPass)
			{
				break;
			}
		}

		return properties;
	}

	internal static PropertyValue ResolveDefaultValue(
		ActionPropertyDefinition property,
		RecipeMetadataRegistry recipeMetadataRegistry)
	{
		return ResolveDefaultValue(
			property.PropertyTypeId,
			property.DefaultValue,
			property.GroupName,
			recipeMetadataRegistry);
	}

	internal static PropertyValue ResolveDefaultValue(
		string propertyTypeId,
		string? defaultValue,
		string? groupName,
		RecipeMetadataRegistry recipeMetadataRegistry)
	{
		var propertyDefinition = recipeMetadataRegistry.GetProperty(propertyTypeId).Value;
		var propertyType = PropertyTypeMapping.FromSystemType(propertyDefinition.SystemType);

		if (!string.IsNullOrEmpty(defaultValue))
		{
			return ParseDefaultValue(defaultValue, propertyType)
				   ?? PropertyValue.FromString(defaultValue);
		}

		if (groupName is not null && recipeMetadataRegistry.GroupExists(groupName).IsSuccess)
		{
			var group = recipeMetadataRegistry.GetGroup(groupName).Value;
			if (group.Items.Count > 0)
			{
				return PropertyValue.FromInt(group.Items.Keys.Min());
			}
		}

		return GetZeroValue(propertyType);
	}

	private static PropertyValue? ParseDefaultValue(string rawValue, PropertyType targetType)
	{
		return targetType switch
		{
			PropertyType.Int => int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intResult)
				? PropertyValue.FromInt(intResult)
				: null,
			PropertyType.Float => float.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var floatResult)
				? PropertyValue.FromFloat(floatResult)
				: null,
			PropertyType.String => PropertyValue.FromString(rawValue),
			_ => null
		};
	}

	private static PropertyValue GetZeroValue(PropertyType type)
	{
		return type switch
		{
			PropertyType.Int => PropertyValue.FromInt(0),
			PropertyType.Float => PropertyValue.FromFloat(0f),
			_ => PropertyValue.FromString("")
		};
	}
}
