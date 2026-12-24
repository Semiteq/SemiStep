namespace SemiStep.Core.Recipes.Helpers;

/// <summary>
/// The active column keys of one step: the action's columns whose effective branch variant (or
/// <see cref="ActivationCondition"/> path for unbranched columns) the step's selector values meet.
/// </summary>
public static class ActiveColumnSetResolver
{
	public static IReadOnlySet<string> Resolve(ActionDefinition action, Step step)
	{
		ArgumentNullException.ThrowIfNull(action);
		ArgumentNullException.ThrowIfNull(step);

		var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var property in action.Properties)
		{
			if (EffectiveActionPropertyResolver.Resolve(property, step.Properties).IsActive)
			{
				active.Add(property.Key);
			}
		}

		return active;
	}
}
