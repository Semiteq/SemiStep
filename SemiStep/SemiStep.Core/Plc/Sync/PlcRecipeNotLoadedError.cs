using FluentResults;

namespace SemiStep.Core.Plc.Sync;

/// <summary>Sync turned off: the PLC recipe failed the check when the app took it.</summary>
public sealed class PlcRecipeNotLoadedError(IReadOnlyList<IError> causes)
	: Error($"The PLC recipe was not loaded: {string.Join("; ", causes.Select(cause => cause.Message))}. Sync is turned off.")
{
	public IReadOnlyList<IError> Causes { get; } = causes;
}
