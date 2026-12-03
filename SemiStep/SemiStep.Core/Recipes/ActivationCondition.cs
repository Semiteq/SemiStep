namespace SemiStep.Core.Recipes;

/// <summary>
/// One selector on a column's activation path: the column is active only while <see cref="SelectorKey"/> holds
/// <see cref="EnablingValue"/>. A column with no conditions is always active.
/// </summary>
public sealed record ActivationCondition(string SelectorKey, int EnablingValue);
