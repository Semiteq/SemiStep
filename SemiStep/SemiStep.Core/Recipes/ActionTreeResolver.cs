using FluentResults;

namespace SemiStep.Core.Recipes;

/// <summary>
/// Resolves each primary action's subaction tree into its column union and per-column activation conditions
/// or branch variants; subactions are not in the output. See docs/architecture/nested-actions.md.
/// </summary>
public static class ActionTreeResolver
{
	public static Result<IReadOnlyList<ActionDefinition>> Resolve(
		IReadOnlyCollection<ActionDefinition> actions,
		IReadOnlyDictionary<string, PropertyTypeDefinition> properties)
	{
		ArgumentNullException.ThrowIfNull(actions);
		ArgumentNullException.ThrowIfNull(properties);

		// Ids are unique upstream (loader rejects duplicates), so last-write-wins is safe.
		var actionsById = new Dictionary<int, ActionDefinition>();
		foreach (var action in actions)
		{
			actionsById[action.Id] = action;
		}

		var roots = actions
			.Where(action => action.Role == ActionRole.Action)
			.ToList();

		var resolved = new List<ActionDefinition>(roots.Count);

		foreach (var root in roots)
		{
			var rootResult = ResolveRoot(root, actionsById, properties);
			if (rootResult.IsFailed)
			{
				return rootResult.ToResult<IReadOnlyList<ActionDefinition>>();
			}

			resolved.Add(rootResult.Value);
		}

		return Result.Ok<IReadOnlyList<ActionDefinition>>(resolved);
	}

	private static Result<ActionDefinition> ResolveRoot(
		ActionDefinition root,
		IReadOnlyDictionary<int, ActionDefinition> actionsById,
		IReadOnlyDictionary<string, PropertyTypeDefinition> properties)
	{
		var union = new List<ActionPropertyDefinition>();
		var indexByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		var onPath = new HashSet<int>();

		var walkResult = Walk(
			root,
			root.Id,
			[],
			actionsById,
			union,
			indexByKey,
			properties,
			onPath);

		return walkResult.IsFailed
			? walkResult.ToResult<ActionDefinition>()
			: Result.Ok(new ActionDefinition(
			id: root.Id,
			uiName: root.UiName,
			deployDuration: root.DeployDuration,
			properties: union,
			formula: root.Formula,
			role: root.Role));
	}

	private static Result Walk(
		ActionDefinition action,
		int rootId,
		IReadOnlyList<ActivationCondition> pathConditions,
		IReadOnlyDictionary<int, ActionDefinition> actionsById,
		List<ActionPropertyDefinition> union,
		Dictionary<string, int> indexByKey,
		IReadOnlyDictionary<string, PropertyTypeDefinition> properties,
		HashSet<int> onPath)
	{
		if (!onPath.Add(action.Id))
		{
			return Result.Fail(
				$"Cycle detected in action reference graph at action id {action.Id}");
		}

		try
		{
			foreach (var column in action.Properties)
			{
				var appendResult = AppendColumn(column, rootId, pathConditions, union, indexByKey, properties);
				if (appendResult.IsFailed)
				{
					return appendResult;
				}

				if (column.Targets is null || column.Targets.Count == 0)
				{
					continue;
				}

				foreach (var (selectorValue, targetId) in column.Targets.OrderBy(entry => entry.Key))
				{
					if (!actionsById.TryGetValue(targetId, out var subaction))
					{
						return Result.Fail(
							$"Column '{column.Key}' targets undefined action id {targetId}");
					}

					var childConditions = new List<ActivationCondition>(pathConditions.Count + 1);
					childConditions.AddRange(pathConditions);
					childConditions.Add(new ActivationCondition(column.Key, selectorValue));

					var childResult = Walk(
						subaction,
						rootId,
						childConditions,
						actionsById,
						union,
						indexByKey,
						properties,
						onPath);

					if (childResult.IsFailed)
					{
						return childResult;
					}
				}
			}

			return Result.Ok();
		}
		finally
		{
			onPath.Remove(action.Id);
		}
	}

	private static Result AppendColumn(
		ActionPropertyDefinition column,
		int rootId,
		IReadOnlyList<ActivationCondition> pathConditions,
		List<ActionPropertyDefinition> union,
		Dictionary<string, int> indexByKey,
		IReadOnlyDictionary<string, PropertyTypeDefinition> properties)
	{
		if (indexByKey.TryGetValue(column.Key, out var existingIndex))
		{
			return BranchVariantRules.MergeRepeatedColumn(
				column, pathConditions, rootId, union, existingIndex, properties);
		}

		var activation = pathConditions.Count == 0
			? null
			: pathConditions.ToList();

		var resolvedColumn = column with
		{
			Targets = null,
			Activation = activation,
			BranchVariants = null
		};

		indexByKey[column.Key] = union.Count;
		union.Add(resolvedColumn);

		return Result.Ok();
	}
}
