namespace SemiStep.Core.Recipes;

/// <summary>
/// Resolves which property metadata applies to a column for the step's current selector values and
/// whether the column is active. Branch variant paths are expected to be mutually exclusive.
/// </summary>
public static class EffectiveActionPropertyResolver
{
	public static EffectiveActionProperty Resolve(
		ActionPropertyDefinition column,
		IReadOnlyDictionary<PropertyId, PropertyValue> properties)
	{
		ArgumentNullException.ThrowIfNull(column);
		ArgumentNullException.ThrowIfNull(properties);

		if (column.BranchVariants is not { Count: > 0 } variants)
		{
			return new EffectiveActionProperty(
				IsPathActive(column.Activation, properties),
				column.PropertyTypeId,
				column.GroupName,
				column.DefaultValue,
				Variant: null);
		}

		ActionPropertyVariant? matched = null;
		foreach (var variant in variants)
		{
			if (!IsPathActive(variant.Path, properties))
			{
				continue;
			}

			if (matched is not null)
			{
				return InactiveFallback(column);
			}

			matched = variant;
		}

		return matched is null
			? InactiveFallback(column)
			: new EffectiveActionProperty(true, matched.PropertyTypeId, column.GroupName, matched.DefaultValue, matched);
	}

	public static IReadOnlyList<string> GetAllPropertyTypeIds(ActionPropertyDefinition column)
	{
		ArgumentNullException.ThrowIfNull(column);

		if (column.BranchVariants is not { Count: > 0 } variants)
		{
			return [column.PropertyTypeId];
		}

		var typeIds = new List<string> { column.PropertyTypeId };
		foreach (var variant in variants)
		{
			if (!typeIds.Contains(variant.PropertyTypeId, StringComparer.Ordinal))
			{
				typeIds.Add(variant.PropertyTypeId);
			}
		}

		return typeIds;
	}

	private static EffectiveActionProperty InactiveFallback(ActionPropertyDefinition column)
	{
		return new EffectiveActionProperty(
			false,
			column.PropertyTypeId,
			column.GroupName,
			column.DefaultValue,
			Variant: null);
	}

	private static bool IsPathActive(
		IReadOnlyList<ActivationCondition>? conditions,
		IReadOnlyDictionary<PropertyId, PropertyValue> properties)
	{
		if (conditions is null || conditions.Count == 0)
		{
			return true;
		}

		foreach (var condition in conditions)
		{
			if (!properties.TryGetValue(new PropertyId(condition.SelectorKey), out var value)
				|| value.Type != PropertyType.Int
				|| value.AsInt() != condition.EnablingValue)
			{
				return false;
			}
		}

		return true;
	}
}
