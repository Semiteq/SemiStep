using FluentResults;

using SemiStep.Core.Shared;

namespace SemiStep.Core.Recipes;

/// <summary>One published session state: the analysis result with the recipe and validity derived from it.</summary>
internal sealed class RecipeRevision(Result<RecipeSnapshot> snapshot)
{
	public Result<RecipeSnapshot> Snapshot { get; } = snapshot;

	public Recipe Recipe { get; } = snapshot.IsSuccess ? snapshot.Value.Recipe : Recipe.Empty;

	public bool IsValid { get; } = snapshot.IsSuccess && !snapshot.Reasons.OfType<Warning>().Any();
}
