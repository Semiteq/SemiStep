using System.Diagnostics;
using System.Globalization;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;

using Avalonia.Headless.XUnit;
using Avalonia.Threading;

using AwesomeAssertions;

using SemiStep.Core.Configuration;
using SemiStep.Core.Plc.State;
using SemiStep.Tests.Core.Helpers;
using SemiStep.Tests.UI.Helpers;

using Xunit;

namespace SemiStep.Tests.Performance;

// Record-only: what the surface that is not shown costs today per edit and per PLC poll tick, at 1,000 steps.
// "Hidden" is a surface whose view was shown once and then detached, as RecipeGridHost leaves it after a flip.
// Marker handlers subscribed just before and just after the hidden surface bracket its own handlers on the
// mutation and execution sources, and markers around the forwarded mark clear bracket that call; a control fixture
// with nothing between the markers gives the floor.
// The run-state holder is built with the first surface, so its handlers fall between the markers too.
[Trait("Category", "Performance")]
[Trait("Component", "UI")]
[Trait("Area", "RecipeGrid")]
public sealed class GridFlipHiddenSurfaceProbe(ITestOutputHelper output)
{
	private const string ConfigName = "WithGroups";
	private const int StepCount = 1000;
	private const int MarkEveryNthStep = 5;
	private const int EditedStepIndex = StepCount / 2;
	private const int RunningLine = StepCount / 2;
	private const int WarmupOperations = 40;
	private const int OperationsPerRun = 40;
	private const int MeasuredRuns = 9;

	private readonly ITestOutputHelper _output = output;

	[AvaloniaFact(Explicit = true)]
	public Task Canonical_GridFlipHiddenSurface_CostPerEditAndPoll()
	{
		return MeasureAsync(GridOrientation.RowsAsSteps);
	}

	[AvaloniaFact(Explicit = true)]
	public Task Transposed_GridFlipHiddenSurface_CostPerEditAndPoll()
	{
		return MeasureAsync(GridOrientation.ColumnsAsSteps);
	}

	private async Task MeasureAsync(GridOrientation orientation)
	{
		var control = await MeasureFixtureAsync(orientation, withHiddenSurface: false);
		var hidden = await MeasureFixtureAsync(orientation, withHiddenSurface: true);
		var name = orientation == GridOrientation.ColumnsAsSteps ? "transposed" : "canonical";

		var report = string.Join(
			Environment.NewLine,
			string.Create(
				CultureInfo.InvariantCulture,
				$"hidden {name} surface: {DateTime.Now:yyyy-MM-dd}, N={StepCount}, marks on every {MarkEveryNthStep}th step"),
			FormatRow($"edit at step {EditedStepIndex}", control.Edit, hidden.Edit),
			FormatRow("poll, time only", control.TimeTick, hidden.TimeTick),
			FormatRow("poll, line change", control.LineTick, hidden.LineTick));
		_output.WriteLine(report);
		File.WriteAllText(Path.Combine(Path.GetTempPath(), $"semistep_grid_flip_hidden_{name}.txt"), report);
	}

	private static async Task<FixtureCost> MeasureFixtureAsync(GridOrientation orientation, bool withHiddenSurface)
	{
		var fixture = new UIFixture();
		await fixture.InitializeAsync(ConfigName);
		fixture.SeedRecipe(StepCount);

		var bracket = new HandlerBracket();
		using var subscriptions = new CompositeDisposable();
		fixture.Coordinator.Mutated += _ => bracket.Start();
		fixture.PlcUiAdapter.ExecutionState.Subscribe(_ => bracket.Start()).DisposeWith(subscriptions);

		var window = GridFlipScene.ShowEmptyWindow(fixture);
		GridFlipScene? scene = null;
		if (withHiddenSurface)
		{
			scene = GridFlipScene.Create(fixture, orientation);
			scene.Surface.Initialize();
			scene.MarkEveryNthStep(MarkEveryNthStep);
			window.Content = scene.View;
			window.UpdateLayout();
			Dispatcher.UIThread.RunJobs();
			window.Content = null;
			Dispatcher.UIThread.RunJobs();
		}

		fixture.Coordinator.Mutated += _ => bracket.Stop();
		fixture.PlcUiAdapter.ExecutionState.Subscribe(_ => bracket.Stop()).DisposeWith(subscriptions);

		var editCount = 0;
		var edit = Measure(bracket, () => Edit(fixture, scene, bracket, editCount++));

		var stepTime = 0f;
		Push(fixture, Running(RunningLine, stepTime));
		var timeTick = Measure(bracket, () => Push(fixture, Running(RunningLine, stepTime += 0.1f)));

		var line = RunningLine;
		var lineTick = Measure(bracket, () => Push(fixture, Running(line = (line + 1) % StepCount, 0f)));

		window.Close();
		Dispatcher.UIThread.RunJobs();
		await fixture.DisposeAsync();

		return new FixtureCost(edit, timeTick, lineTick);
	}

	private static OperationCost Measure(HandlerBracket bracket, Action operation)
	{
		for (var i = 0; i < WarmupOperations; i++)
		{
			operation();
		}

		GC.Collect();
		GC.WaitForPendingFinalizers();

		var microseconds = new List<double>(MeasuredRuns);
		var bytes = new List<double>(MeasuredRuns);
		for (var run = 0; run < MeasuredRuns; run++)
		{
			bracket.Reset();
			for (var i = 0; i < OperationsPerRun; i++)
			{
				operation();
			}

			microseconds.Add(Stopwatch.GetElapsedTime(0, bracket.ElapsedTicks).TotalMicroseconds / OperationsPerRun);
			bytes.Add((double)bracket.AllocatedBytes / OperationsPerRun);
		}

		return new OperationCost(GridFlipScene.Median(microseconds), GridFlipScene.Median(bytes));
	}

	// Mirrors the shown surface's cell edit: the coordinator update, then the clear of the edited cell's mark that the
	// router forwards to the hidden surface.
	private static void Edit(UIFixture fixture, GridFlipScene? hiddenScene, HandlerBracket bracket, int editCount)
	{
		var value = (10 + (editCount % 50)).ToString(CultureInfo.InvariantCulture);
		fixture.Coordinator
			.UpdateStepProperty(EditedStepIndex, RecipeTestDriver.StepDurationColumn, value)
			.IsSuccess.Should().BeTrue("a failed edit would measure the rejection path");
		bracket.Start();
		hiddenScene?.ClearCellMark(EditedStepIndex, RecipeTestDriver.StepDurationColumn);
		bracket.Stop();
		Dispatcher.UIThread.RunJobs();
	}

	private static void Push(UIFixture fixture, PlcExecutionInfo info)
	{
		fixture.S7Service.PushExecutionState(info);
		Dispatcher.UIThread.RunJobs();
	}

	private static PlcExecutionInfo Running(int line, float stepTime)
	{
		return PlcExecutionInfo.Empty with { RecipeActive = true, ActualLine = line, StepCurrentTime = stepTime };
	}

	private static string FormatRow(string label, OperationCost control, OperationCost hidden)
	{
		return string.Create(
			CultureInfo.InvariantCulture,
			$"{label,-20} hidden {hidden.Microseconds,8:F1} us {hidden.Bytes,9:F0} B   control floor {control.Microseconds,6:F1} us {control.Bytes,6:F0} B");
	}

	private readonly record struct OperationCost(double Microseconds, double Bytes);

	private readonly record struct FixtureCost(OperationCost Edit, OperationCost TimeTick, OperationCost LineTick);

	// Accumulates the time and allocations between a start marker and the next stop marker on the UI thread.
	private sealed class HandlerBracket
	{
		private long _startTimestamp;
		private long _startBytes;

		public long ElapsedTicks { get; private set; }

		public long AllocatedBytes { get; private set; }

		public void Start()
		{
			_startBytes = GC.GetAllocatedBytesForCurrentThread();
			_startTimestamp = Stopwatch.GetTimestamp();
		}

		public void Stop()
		{
			var now = Stopwatch.GetTimestamp();
			var bytes = GC.GetAllocatedBytesForCurrentThread();
			ElapsedTicks += now - _startTimestamp;
			AllocatedBytes += bytes - _startBytes;
		}

		public void Reset()
		{
			ElapsedTicks = 0;
			AllocatedBytes = 0;
		}
	}
}
