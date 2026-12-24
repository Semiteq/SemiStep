using FluentResults;

namespace SemiStep.Core.Recipes;

/// <summary>
/// Validates repeated column declarations and merges mutually exclusive branch declarations
/// of one key into one union slot with branch variants. See docs/architecture/nested-actions.md.
/// </summary>
internal static class BranchVariantRules
{
	public static Result MergeRepeatedColumn(
		ActionPropertyDefinition column,
		IReadOnlyList<ActivationCondition> candidatePath,
		int rootId,
		List<ActionPropertyDefinition> union,
		int existingIndex,
		IReadOnlyDictionary<string, PropertyTypeDefinition> properties)
	{
		var existing = union[existingIndex];
		var declarations = GetExistingDeclarations(existing);

		foreach (var declaration in declarations)
		{
			if (declaration.Path.SequenceEqual(candidatePath))
			{
				return CheckIdenticalPath(column, declaration, existing.GroupName, rootId);
			}

			if (!AreMutuallyExclusive(declaration.Path, candidatePath))
			{
				return BuildOverlapFailure(column, declaration.PropertyTypeId, rootId);
			}
		}

		return MergeMutuallyExclusive(column, candidatePath, rootId, union, existingIndex, properties);
	}

	private static IReadOnlyList<ActionPropertyVariant> GetExistingDeclarations(ActionPropertyDefinition existing)
	{
		return existing.BranchVariants is { Count: > 0 } variants
			? variants
			:
			[
				new ActionPropertyVariant(
					existing.Activation ?? [],
					existing.PropertyTypeId,
					existing.DefaultValue)
			];
	}

	private static Result CheckIdenticalPath(
		ActionPropertyDefinition column,
		ActionPropertyVariant declaration,
		string? groupName,
		int rootId)
	{
		if (!string.Equals(declaration.PropertyTypeId, column.PropertyTypeId, StringComparison.Ordinal))
		{
			return BuildConflictingTypesFailure(column.Key, declaration.PropertyTypeId, column.PropertyTypeId, rootId);
		}

		var defaultDiffers = !string.Equals(declaration.DefaultValue, column.DefaultValue, StringComparison.Ordinal);
		var groupDiffers = !string.Equals(groupName, column.GroupName, StringComparison.Ordinal);
		if (defaultDiffers || groupDiffers)
		{
			return Result.Fail(
				$"[action {rootId}] Column key '{column.Key}' is declared repeatedly on the same selector path with "
				+ "ambiguous default_value or group_name values; duplicates on one path must match");
		}

		return Result.Ok();
	}

	private static Result BuildOverlapFailure(
		ActionPropertyDefinition column,
		string existingPropertyTypeId,
		int rootId)
	{
		if (!string.Equals(existingPropertyTypeId, column.PropertyTypeId, StringComparison.Ordinal))
		{
			return BuildConflictingTypesFailure(column.Key, existingPropertyTypeId, column.PropertyTypeId, rootId);
		}

		return Result.Fail(
			$"[action {rootId}] Column key '{column.Key}' is activated by more than one selector condition at once "
			+ "(overlapping selector paths). Branch variants require mutually exclusive selector paths");
	}

	private static Result MergeMutuallyExclusive(
		ActionPropertyDefinition column,
		IReadOnlyList<ActivationCondition> candidatePath,
		int rootId,
		List<ActionPropertyDefinition> union,
		int existingIndex,
		IReadOnlyDictionary<string, PropertyTypeDefinition> properties)
	{
		var existing = union[existingIndex];
		if (column.GroupName is not null || existing.GroupName is not null)
		{
			return Result.Fail(
				$"[action {rootId}] Column key '{column.Key}' cannot merge branch variants with group_name "
				+ $"('{column.GroupName ?? existing.GroupName}'); shared variant columns must not declare group_name");
		}

		if (!TryGetMappedPropertyType(properties, column.PropertyTypeId, out var candidateType))
		{
			return BuildUnknownPropertyTypeFailure(column.Key, column.PropertyTypeId, rootId);
		}

		if (!TryGetMappedPropertyType(properties, existing.PropertyTypeId, out var slotType))
		{
			return BuildUnknownPropertyTypeFailure(column.Key, existing.PropertyTypeId, rootId);
		}

		if (candidateType != slotType)
		{
			return BuildConflictingTypesFailure(column.Key, existing.PropertyTypeId, column.PropertyTypeId, rootId);
		}

		if (!IsNumeric(slotType))
		{
			return Result.Fail(
				$"[action {rootId}] Column key '{column.Key}' cannot merge branch variant property type "
				+ $"'{column.PropertyTypeId}': branch variants require numeric int or float system_type");
		}

		var mergedVariants = BuildMergedVariants(existing, column, candidatePath);
		union[existingIndex] = existing with
		{
			Activation = null,
			BranchVariants = mergedVariants,
			Targets = null
		};

		return Result.Ok();
	}

	private static bool TryGetMappedPropertyType(
		IReadOnlyDictionary<string, PropertyTypeDefinition> properties,
		string propertyTypeId,
		out PropertyType mappedType)
	{
		if (properties.TryGetValue(propertyTypeId, out var definition))
		{
			mappedType = PropertyTypeMapping.FromSystemType(definition.SystemType);
			return true;
		}

		mappedType = default;
		return false;
	}

	private static bool IsNumeric(PropertyType propertyType)
	{
		return propertyType is PropertyType.Float or PropertyType.Int;
	}

	private static List<ActionPropertyVariant> BuildMergedVariants(
		ActionPropertyDefinition existing,
		ActionPropertyDefinition column,
		IReadOnlyList<ActivationCondition> candidatePath)
	{
		List<ActionPropertyVariant> merged = existing.BranchVariants is { Count: > 0 } variants
			? [.. variants]
			:
			[
				new ActionPropertyVariant(
					existing.Activation is null ? [] : [.. existing.Activation],
					existing.PropertyTypeId,
					existing.DefaultValue)
			];

		merged.Add(new ActionPropertyVariant([.. candidatePath], column.PropertyTypeId, column.DefaultValue));
		return merged;
	}

	private static bool AreMutuallyExclusive(
		IReadOnlyList<ActivationCondition> firstPath,
		IReadOnlyList<ActivationCondition> secondPath)
	{
		foreach (var first in firstPath)
		{
			foreach (var second in secondPath)
			{
				if (string.Equals(first.SelectorKey, second.SelectorKey, StringComparison.Ordinal)
					&& first.EnablingValue != second.EnablingValue)
				{
					return true;
				}
			}
		}

		return false;
	}

	private static Result BuildConflictingTypesFailure(
		string key,
		string firstPropertyTypeId,
		string secondPropertyTypeId,
		int rootId)
	{
		return Result.Fail(
			$"[action {rootId}] Column key '{key}' is reachable with conflicting property types "
			+ $"'{firstPropertyTypeId}' and '{secondPropertyTypeId}'");
	}

	private static Result BuildUnknownPropertyTypeFailure(string key, string propertyTypeId, int rootId)
	{
		return Result.Fail(
			$"[action {rootId}] Column key '{key}' references unknown property_type_id '{propertyTypeId}' during branch variant merge");
	}
}
