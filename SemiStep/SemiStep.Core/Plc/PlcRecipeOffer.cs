using SemiStep.Core.Recipes;

namespace SemiStep.Core.Plc;

/// <summary>The PLC recipe a comparison offered: to a conflict answer, or to the reconnect take.</summary>
internal readonly record struct PlcRecipeOffer(long ComparisonId, Recipe PlcRecipe, bool IsConflict);
