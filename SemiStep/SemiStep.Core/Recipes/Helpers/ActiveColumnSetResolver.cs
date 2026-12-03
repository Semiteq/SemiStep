namespace SemiStep.Core.Recipes.Helpers;

/// <summary>
/// The active column keys of one step: the action's columns whose every <see cref="ActivationCondition"/>
/// the step's selector values meet.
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
			if (IsColumnActive(property, step))
			{
				active.Add(property.Key);
			}
		}

		return active;
	}

	private static bool IsColumnActive(ActionPropertyDefinition property, Step step)
	{
		if (property.Activation is null || property.Activation.Count == 0)
		{
			return true;
		}

		foreach (var condition in property.Activation)
		{
			if (!IsConditionMet(condition, step))
			{
				return false;
			}
		}

		return true;
	}

	private static bool IsConditionMet(ActivationCondition condition, Step step)
	{
		var selectorId = new PropertyId(condition.SelectorKey);
		return step.Properties.TryGetValue(selectorId, out var value) && value.Type == PropertyType.Int && value.AsInt() == condition.EnablingValue;
	}
}
