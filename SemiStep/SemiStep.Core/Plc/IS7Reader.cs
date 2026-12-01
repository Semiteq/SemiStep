using FluentResults;

using SemiStep.Core.Recipes;

namespace SemiStep.Core.Plc;

/// <summary>A recipe that is not committed on the PLC reads as <see cref="Sync.RecipeNotCommittedError"/>.</summary>
public interface IS7Reader
{
	Task<Result<Recipe>> ReadRecipeFromPlcAsync(CancellationToken ct = default);
	Task<Result<int>> ReadProtocolVersionAsync(CancellationToken ct = default);
}
