using SemiStep.Core.Shared;

namespace SemiStep.Core.Plc.Sync;

/// <summary>The PLC recipe the operator chose to take was gone by the take, so the screen recipe was written.</summary>
public sealed class PlcRecipeAbsentWarning() : Warning("The PLC holds no recipe. The screen recipe was written.")
{
}
