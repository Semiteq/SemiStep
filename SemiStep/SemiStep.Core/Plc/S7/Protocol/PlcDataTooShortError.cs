using FluentResults;

namespace SemiStep.Core.Plc.S7.Protocol;

/// <summary>A data block read returned fewer bytes than its layout needs, so nothing was decoded.</summary>
public sealed class PlcDataTooShortError(int actualLength, int expectedLength)
	: Error($"PLC data length {actualLength} is less than expected {expectedLength}")
{
	public int ActualLength { get; } = actualLength;

	public int ExpectedLength { get; } = expectedLength;
}
