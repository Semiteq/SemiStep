using FluentResults;

namespace SemiStep.Core.Plc;

/// <summary>A reconnect comparison offered the PLC recipe to an empty screen, and nothing subscribes to take it.</summary>
public sealed class ReconnectTakeUnsubscribedError()
	: Error("Nothing takes the PLC recipe offered on reconnect")
{
}
