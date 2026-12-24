namespace SemiStep.Core.Recipes;

/// <summary>
/// One branch-specific variant of a shared column: the full selector condition path that activates it
/// and the property type and default value in effect while that path matches.
/// </summary>
public sealed record ActionPropertyVariant(
	IReadOnlyList<ActivationCondition> Path,
	string PropertyTypeId,
	string? DefaultValue);
