using FluentResults;

namespace SemiStep.Core.Recipes.Errors;

public sealed class ColumnNotActiveError(string key, string actionName)
	: Error($"Column '{key}' is not active for action '{actionName}'")
{
	public string Key { get; } = key;
	public string ActionName { get; } = actionName;
}
