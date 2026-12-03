using Avalonia.Headless.XUnit;

using SemiStep.Tests.Performance.Harness;

using Xunit;

namespace SemiStep.Tests.Performance;

// Memory-retention gate; both drivers run the same scenario to localize a leak. See docs/perf/README.md.
[Trait("Category", "Performance")]
[Trait("Component", "UI")]
[Trait("Area", "RecipeGrid")]
public sealed class GridRetentionProbe(ITestOutputHelper output, PerfActualsFixture actuals)
{
	private const string ConfigName = "WideParams";
	private const int SeedSteps = 300;
	private const int TransposedWindowWidth = 1400;
	private const int CanonicalWindowWidth = 1600;
	private const int WindowHeight = 800;
	private const int CheckpointRoundTrips = 75;
	private const int WorkloadRoundTrips = 150;

	// Measured noise and leak sizes: docs/perf/README.md, "GridRetentionProbe".
	private const long RetainedPerRoundTripGuardBytes = 20_000;

	// Measured survivor counts: docs/perf/README.md, "GridRetentionProbe".
	private const int MaxSurvivingContainers = 64;

	private readonly ITestOutputHelper _output = output;
	private readonly PerfActualsFixture _actuals = actuals;

	[AvaloniaFact(Explicit = true)]
	public async Task Transposed_ScrollRetention_FlatFloor()
	{
		await using var driver = await TransposedGridDriver.CreateAsync(
			ConfigName, SeedSteps, TransposedWindowWidth, WindowHeight);

		var result = await MeasureRetentionAsync(driver);
		Emit("transposed", result);
		AssertFlatDelta("transposed", result);
		AssertBoundedSurvivors("transposed", result);

		// Absolute floor is telemetry only: a 20% tolerance on a ~40 MB floor would hide a slow leak, so the
		// flat-delta invariant and the survivor cap above are this probe's hard gates. Report it, never fail on it.
		PerfMetricGate.RecordAdvisory(
			_actuals, PerfBaselines.Load(), _output, PerfMetricNames.TransposedRetentionFloorBytes, result.Floor1);
	}

	[AvaloniaFact(Explicit = true)]
	public async Task Canonical_ScrollRetention_FlatFloor()
	{
		await using var driver = await CanonicalGridDriver.CreateAsync(
			ConfigName, SeedSteps, CanonicalWindowWidth, WindowHeight);

		var result = await MeasureRetentionAsync(driver);
		Emit("canonical", result);
		AssertFlatDelta("canonical", result);
		AssertBoundedSurvivors("canonical", result);

		PerfMetricGate.RecordAdvisory(
			_actuals, PerfBaselines.Load(), _output, PerfMetricNames.CanonicalRetentionFloorBytes, result.Floor1);
	}

	// Mid-point floor sample so linearity is observed directly rather than assumed.
	private static async Task<RetentionResult> MeasureRetentionAsync(IRecipeGridDriver driver)
	{
		var runner = new PerfScenarioRunner();
		var lastIndex = driver.ItemCount - 1;

		// Realize every item once so the bounded, one-time lazy population is already paid before floor0;
		// only transient control-layer churn can move the floor after this.
		for (var index = 0; index <= lastIndex; index++)
		{
			await driver.ScrollToColumnAsync(index);
		}

		await driver.ScrollToColumnAsync(0);

		var floor0 = await runner.SampleRetainedFloorAsync();

		for (var i = 0; i < CheckpointRoundTrips; i++)
		{
			await RoundTripAsync(driver, lastIndex);
		}

		var floorMid = await runner.SampleRetainedFloorAsync();

		for (var i = CheckpointRoundTrips; i < WorkloadRoundTrips; i++)
		{
			await RoundTripAsync(driver, lastIndex);
		}

		var floor1 = await runner.SampleRetainedFloorAsync();

		// Survivors = containers the control stack still roots after the viewport is parked away; only
		// weak references outlive this scope, so the probe itself roots nothing.
		await driver.ScrollToColumnAsync(lastIndex);
		var endContainers = driver.RealizedContainers
			.Select(container => new WeakReference(container))
			.ToList();
		var realizedAtEnd = endContainers.Count;

		await driver.ScrollToColumnAsync(0);

		var floorFinal = await runner.SampleRetainedFloorAsync();
		var containerSurvivors = endContainers.Count(reference => reference.IsAlive);
		endContainers = null;

		return new RetentionResult(
			Floor0: floor0,
			FloorMid: floorMid,
			Floor1: floor1,
			FloorFinal: floorFinal,
			RealizedAtEnd: realizedAtEnd,
			ContainerSurvivors: containerSurvivors);
	}

	private static async Task RoundTripAsync(IRecipeGridDriver driver, int lastIndex)
	{
		await driver.ScrollToColumnAsync(lastIndex);
		await driver.ScrollToColumnAsync(0);
	}

	private void Emit(string surfaceLabel, RetentionResult result)
	{
		var deltaTotal = result.Floor1 - result.Floor0;
		var perRoundTrip = deltaTotal / (double)WorkloadRoundTrips;
		var firstHalf = result.FloorMid - result.Floor0;
		var secondHalf = result.Floor1 - result.FloorMid;
		// Verdict must track the gate (which fails only on positive growth past the guard): a floor that
		// shrank past the guard is not a leak, so it reads FLAT rather than GROWING.
		var verdict = perRoundTrip >= RetainedPerRoundTripGuardBytes
			? "GROWING (leak)"
			: perRoundTrip <= -RetainedPerRoundTripGuardBytes
				? "SHRANK (no leak)"
				: "FLAT (no leak)";

		var lines = new List<string>
		{
			$"surface                     = {surfaceLabel}",
			$"config / seed steps         = {ConfigName} / {SeedSteps}",
			$"round-trips (half/full)     = {CheckpointRoundTrips} / {WorkloadRoundTrips}",
			$"floor @0   round-trips      = {result.Floor0,15:N0} bytes",
			$"floor @{CheckpointRoundTrips,-3} round-trips      = {result.FloorMid,15:N0} bytes  (+{firstHalf,13:N0} vs @0)",
			$"floor @{WorkloadRoundTrips,-3} round-trips      = {result.Floor1,15:N0} bytes  (+{secondHalf,13:N0} vs @{CheckpointRoundTrips})",
			$"floor after park+GC         = {result.FloorFinal,15:N0} bytes",
			$"retained delta @0..@{WorkloadRoundTrips}      = {deltaTotal,15:N0} bytes total",
			$"retained per round-trip     = {perRoundTrip,15:N0} bytes",
			$"realized containers @end    = {result.RealizedAtEnd}",
			$"container survivors @start  = {result.ContainerSurvivors}  (bounded pool is normal)",
			$"VERDICT                     = {verdict}",
			string.Empty,
		};

		var report = string.Join(Environment.NewLine, lines);
		_output.WriteLine(report);

		var path = Path.Combine(Path.GetTempPath(), "semistep_retention_probe.txt");
		File.AppendAllText(path, report + Environment.NewLine);
	}

	private static void AssertFlatDelta(string label, RetentionResult result)
	{
		var perRoundTrip = (result.Floor1 - result.Floor0) / (double)WorkloadRoundTrips;
		Assert.True(
			perRoundTrip < RetainedPerRoundTripGuardBytes,
			$"{label}: post-GC retained floor grew {perRoundTrip:N0} bytes per scroll round-trip over " +
			$"{WorkloadRoundTrips} cycles (floor {result.Floor0:N0} -> {result.Floor1:N0}), above the " +
			$"{RetainedPerRoundTripGuardBytes:N0} flat-delta guard: this is a retention leak, not transient churn.");
	}

	private static void AssertBoundedSurvivors(string label, RetentionResult result)
	{
		Assert.True(
			result.RealizedAtEnd < SeedSteps,
			$"{label}: {result.RealizedAtEnd} containers realized at the endpoint of a {SeedSteps}-step recipe; " +
			"virtualization must keep realization viewport-bound, well under the full count.");
		Assert.True(
			result.ContainerSurvivors <= MaxSurvivingContainers,
			$"{label}: {result.ContainerSurvivors} container survivors exceed the {MaxSurvivingContainers} " +
			"viewport-derived cap after parking the viewport away; the control stack is rooting more than a " +
			"recycling pool's bounded viewport-worth (a control-layer retention leak).");
	}

	private readonly record struct RetentionResult(
		long Floor0,
		long FloorMid,
		long Floor1,
		long FloorFinal,
		int RealizedAtEnd,
		int ContainerSurvivors);
}
