using FluentResults;

namespace SemiStep.Core.Plc;

/// <summary>
/// A turn-off the app decided in <paramref name="SyncPeriod"/>; a failure-cap turn-off holds only while the
/// failures it counted still stand.
/// </summary>
internal readonly record struct SyncTurnOff(long SyncPeriod, IError Reason, bool IsFailureCap);
