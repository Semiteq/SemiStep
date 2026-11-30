using FluentResults;

namespace SemiStep.Core.Plc.Sync;

/// <summary>A send-now met sync off, a write pause, recipe warnings or a disposed coordinator.</summary>
internal sealed class WriteNotAllowedError()
	: Error("A write to the PLC is not allowed now")
{
}
