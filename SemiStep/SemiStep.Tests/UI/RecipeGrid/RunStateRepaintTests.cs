using Avalonia.Headless.XUnit;
using Avalonia.Threading;

using AwesomeAssertions;

using SemiStep.Core.Plc.State;
using SemiStep.Tests.Core.Helpers;
using SemiStep.Tests.UI.Helpers;

using SemiStep.UI.RecipeGrid;

using Xunit;

namespace SemiStep.Tests.UI.RecipeGrid;

// Both surfaces paint the run state from one holder: after every rebuild and mutation, and on a surface built
// mid-run or after a stop, never only on the next execution edge.
[Trait("Component", "UI")]
[Trait("Area", "ExecutionHighlight")]
[Trait("Category", "Integration")]
public sealed class RunStateRepaintTests : IAsyncLifetime
{
	private const int StepCount = 6;
	private const string Canonical = "canonical";
	private const string Transposed = "transposed";

	private readonly UIFixture _fixture = new();

	public async ValueTask InitializeAsync()
	{
		await _fixture.InitializeAsync();
		_fixture.SetSyncEnabled(true);
		_fixture.SeedRecipe(StepCount);
	}

	public ValueTask DisposeAsync()
	{
		return _fixture.DisposeAsync();
	}

	[AvaloniaFact]
	public void RunStart_ClearsTheMarksOnBothSurfaces_OncePerRun()
	{
		var canonical = Show(Canonical);
		var transposed = Show(Transposed);
		Mark(canonical, 2);
		Mark(transposed, 2);

		Run(0);

		canonical.Rows().Should().OnlyContain(row => row.ChangedColumns.Count == 0);
		transposed.Rows().Should().OnlyContain(row => row.ChangedColumns.Count == 0);

		Mark(canonical, 4);
		Mark(transposed, 4);
		Run(1);

		canonical.Rows()[4].ChangedColumns.Should().NotBeEmpty("a line change inside the run is not a run start");
		transposed.Rows()[4].ChangedColumns.Should().NotBeEmpty("a line change inside the run is not a run start");
	}

	[AvaloniaTheory]
	[InlineData(Canonical)]
	[InlineData(Transposed)]
	public void RowsInsertedDuringARun_ArePaintedAtOnce(string orientation)
	{
		var surface = Show(orientation);
		Run(3);

		_fixture.Coordinator.InsertStep(1, RecipeTestDriver.WaitActionId).IsSuccess.Should().BeTrue();
		Dispatcher.UIThread.RunJobs();

		RowStates(surface).Should().Equal("past", "past", "past", "running", "idle", "idle", "idle");
	}

	[AvaloniaTheory]
	[InlineData(Canonical)]
	[InlineData(Transposed)]
	public void EditWhileIdle_ClearsTheTints(string orientation)
	{
		var surface = Show(orientation);
		Run(2);
		Stop();

		_fixture.Coordinator.UpdateStepProperty(0, RecipeTestDriver.StepDurationColumn, "7").IsSuccess.Should().BeTrue();

		RowStates(surface).Should().OnlyContain(state => state == "idle");
	}

	[AvaloniaTheory]
	[InlineData(Canonical)]
	[InlineData(Transposed)]
	public void RebuildAfterAStop_KeepsTheStopMarkerAndTheTints(string orientation)
	{
		var surface = Show(orientation);
		Run(0, 1, 2);
		Stop();

		surface.Surface.Initialize();

		RowStates(surface).Should().Equal("past", "past", "stop", "idle", "idle", "idle");
	}

	[AvaloniaTheory]
	[InlineData(Canonical)]
	[InlineData(Transposed)]
	public void SurfaceBuiltAfterAStop_ShowsTheStopMarkerAndTheTints(string orientation)
	{
		Show(orientation == Canonical ? Transposed : Canonical);
		Run(0, 1, 2);
		Stop();

		var surface = Show(orientation);

		RowStates(surface).Should().Equal("past", "past", "stop", "idle", "idle", "idle");
	}

	[AvaloniaTheory]
	[InlineData(Canonical)]
	[InlineData(Transposed)]
	public async Task SaveAfterAStop_KeepsTheStopMarker(string orientation)
	{
		var surface = Show(orientation);
		Run(2);
		Stop();
		var path = Path.Combine(Path.GetTempPath(), $"semistep-run-state-save-{Guid.NewGuid():N}.csv");
		try
		{
			(await _fixture.Coordinator.SaveRecipeAsync(path)).IsSuccess.Should().BeTrue();
			Dispatcher.UIThread.RunJobs();
		}
		finally
		{
			File.Delete(path);
		}

		RowStates(surface).Should().Equal("past", "past", "stop", "idle", "idle", "idle");
	}

	[AvaloniaTheory]
	[InlineData(Canonical)]
	[InlineData(Transposed)]
	public void SurfaceBuiltMidRun_PaintsTheRunAtOnce_AndSeesNoRunStart(string orientation)
	{
		Show(orientation == Canonical ? Transposed : Canonical);
		Run(2);

		var surface = Show(orientation);

		RowStates(surface).Should().Equal("past", "past", "running", "idle", "idle", "idle");

		Mark(surface, 4);
		Run(3);

		surface.Rows()[4].ChangedColumns.Should().NotBeEmpty("a surface built mid-run must not read the run as starting");
	}

	[AvaloniaTheory]
	[InlineData(Canonical)]
	[InlineData(Transposed)]
	public void LinkLossDuringARun_KeepsTheRunPainted_AndTheReconnectKeepsTheMarks(string orientation)
	{
		var surface = Show(orientation);
		Run(2);

		LoseTheLink();
		var statesDuringTheLoss = RowStates(surface);
		Mark(surface, 4);
		RestoreTheLink();
		Run(3);

		statesDuringTheLoss.Should().Equal("past", "past", "running", "idle", "idle", "idle");
		surface.Rows()[4].ChangedColumns.Should().NotBeEmpty("the reconnect finds the same run, not a new one");
	}

	[AvaloniaTheory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task RecipeReplacedAroundTheReconnect_KeepsTheMarks(bool isReplacedBeforeTheFirstReading)
	{
		var surface = Show(Canonical);
		Run(2);
		LoseTheLink();
		RestoreTheLink();

		if (isReplacedBeforeTheFirstReading)
		{
			await ReplaceAndMarkAsync(surface);
			Run(3);
		}
		else
		{
			Run(3);
			await ReplaceAndMarkAsync(surface);
		}

		Run(4);

		surface.Rows()[4].ChangedColumns.Should().NotBeEmpty("neither order makes the reconnect a run start");
	}

	[AvaloniaFact]
	public void StopThenStart_ClearsTheMarksOfTheNewRunOnce()
	{
		var surface = Show(Canonical);
		Run(2);
		Stop();
		Mark(surface, 4);

		Run(0);

		surface.Rows()[4].ChangedColumns.Should().BeEmpty("a stop read on a live link ends the run");
	}

	private async Task ReplaceAndMarkAsync(ShownSurface surface)
	{
		await _fixture.ReloadFromCsvAsync();
		Dispatcher.UIThread.RunJobs();
		Mark(surface, 4);
	}

	// The link-loss path marks the link down before the monitor publishes Empty.
	private void LoseTheLink()
	{
		_fixture.S7Service.IsConnected = false;
		Stop();
	}

	// A monitor start publishes Empty before its first reading.
	private void RestoreTheLink()
	{
		_fixture.S7Service.IsConnected = true;
		Stop();
	}

	private ShownSurface Show(string orientation)
	{
		if (orientation == Canonical)
		{
			var canonical = _fixture.CreateCanonicalSurface();
			canonical.Initialize();
			return new ShownSurface(canonical, () => canonical.RecipeRows);
		}

		var transposed = _fixture.CreateTransposedSurface();
		transposed.Initialize();
		return new ShownSurface(transposed, () => [.. transposed.StepColumns.Select(column => column.Row)]);
	}

	private static void Mark(ShownSurface surface, int stepIndex)
	{
		surface.Rows()[stepIndex].MarkChanged([RecipeTestDriver.StepDurationColumn]);
	}

	private void Run(params int[] lines)
	{
		foreach (var line in lines)
		{
			Push(PlcExecutionInfo.Empty with { RecipeActive = true, ActualLine = line });
		}
	}

	private void Stop()
	{
		Push(PlcExecutionInfo.Empty);
	}

	private void Push(PlcExecutionInfo info)
	{
		_fixture.S7Service.PushExecutionState(info);
		Dispatcher.UIThread.RunJobs();
	}

	private static List<string> RowStates(ShownSurface surface)
	{
		return [.. surface.Rows().Select(row =>
			row.IsCurrentStep ? "running"
			: row.IsStopStep ? (row.IsPastStep ? "stop" : "stop-not-past")
			: row.IsPastStep ? "past"
			: "idle")];
	}

	private sealed record ShownSurface(IRecipeGridSurface Surface, Func<IReadOnlyList<RecipeRowViewModel>> Rows);
}
