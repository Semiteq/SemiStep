namespace SemiStep.Core.Recipes;

/// <summary>
/// Effective metadata and active state of one column for a step's current selector values.
/// </summary>
public sealed record EffectiveActionProperty(
	bool IsActive,
	string PropertyTypeId,
	string? GroupName,
	string? DefaultValue,
	ActionPropertyVariant? Variant);
