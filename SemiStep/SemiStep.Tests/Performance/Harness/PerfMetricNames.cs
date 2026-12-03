namespace SemiStep.Tests.Performance.Harness;

// The drift guard asserts this list equals the keys in docs/perf/baselines.json, so a renamed or dropped
// metric fails the normal suite instead of turning its gate record-only.
internal static class PerfMetricNames
{
	public const string TransposedViewportJumpBytesPerColumn = "transposed.viewportJump.bytesPerColumn";
	public const string CanonicalViewportJumpBytesPerColumn = "canonical.viewportJump.bytesPerColumn";
	public const string TransposedPerAddBytesN20 = "transposed.perAdd.bytes.n20";
	public const string TransposedPerAddBytesN120 = "transposed.perAdd.bytes.n120";
	public const string TransposedRetentionFloorBytes = "transposed.retention.floorBytes";
	public const string CanonicalRetentionFloorBytes = "canonical.retention.floorBytes";
	public const string CorePerAppendBytesN10 = "core.perAppend.bytes.n10";
	public const string CorePerAppendBytesN100 = "core.perAppend.bytes.n100";
	public const string CorePerAppendBytesN500 = "core.perAppend.bytes.n500";

	public static readonly IReadOnlyList<string> All =
	[
		TransposedViewportJumpBytesPerColumn,
		CanonicalViewportJumpBytesPerColumn,
		TransposedPerAddBytesN20,
		TransposedPerAddBytesN120,
		TransposedRetentionFloorBytes,
		CanonicalRetentionFloorBytes,
		CorePerAppendBytesN10,
		CorePerAppendBytesN100,
		CorePerAppendBytesN500,
	];

	// The Core probe measures per-append bytes at a swept recipe size; each size maps to a fixed constant so
	// a swept name never drifts from the committed baseline key.
	public static string CorePerAppendBytes(int size)
	{
		return size switch
		{
			10 => CorePerAppendBytesN10,
			100 => CorePerAppendBytesN100,
			500 => CorePerAppendBytesN500,
			_ => throw new KeyNotFoundException(
				$"No core per-append metric constant for recipe size {size}; add one to PerfMetricNames."),
		};
	}
}
