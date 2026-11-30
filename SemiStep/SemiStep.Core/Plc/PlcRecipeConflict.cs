using SemiStep.Core.Recipes;

namespace SemiStep.Core.Plc;

/// <summary>A comparison found a different PLC recipe; an answer counts only while its comparison is current.</summary>
public sealed record PlcRecipeConflict(long ComparisonId, Recipe Local, Recipe Plc);
