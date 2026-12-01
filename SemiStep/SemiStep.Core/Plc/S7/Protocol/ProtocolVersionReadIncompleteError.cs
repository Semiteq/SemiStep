using FluentResults;

namespace SemiStep.Core.Plc.S7.Protocol;

public sealed class ProtocolVersionReadIncompleteError(int actualBytes, int expectedBytes)
	: Error($"Protocol version read returned {actualBytes} bytes, expected {expectedBytes}")
{
	public int ActualBytes { get; } = actualBytes;

	public int ExpectedBytes { get; } = expectedBytes;
}
