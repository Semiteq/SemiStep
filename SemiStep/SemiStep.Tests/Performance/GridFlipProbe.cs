using System.Diagnostics;
using System.Globalization;

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;

using AwesomeAssertions;

using Microsoft.Extensions.Logging.Abstractions;

using SemiStep.Core.Configuration;
using SemiStep.Core.Recipes;
using SemiStep.Tests.UI.Helpers;

using SemiStep.UI.RecipeGrid;
using SemiStep.UI.RecipeGrid.Transposed;

using Xunit;

namespace SemiStep.Tests.Performance;

// Record-only: the flip into one orientation at 1,000 steps, the future one against today's, interleaved per sample
// so drift between the hybrid CPU's core types hits both alike. Milliseconds are printed against the flip budget,
// never asserted.
// Future: (a) rebuild the surface from the session and restore the marks the outgoing surface captured into a
// ChangeMarkHistory, with the view detached but still bound; (b) swap the outgoing view for it and run one layout pass.
// Today: both surfaces live, both views cached in the real RecipeGridHost; the router toggle, the Content swap and one
// layout pass.
[Trait("Category", "Performance")]
[Trait("Component", "UI")]
[Trait("Area", "RecipeGrid")]
public sealed class GridFlipProbe(ITestOutputHelper output)
{
	private const string ConfigName = "WithGroups";
	private const int StepCount = 1000;
	private const int MarkEveryNthStep = 5;
	private const int WarmupFlips = 3;
	private const int MeasuredFlips = 15;
	private const double FlipBudgetMilliseconds = 300;

	private readonly ITestOutputHelper _output = output;

	[AvaloniaFact(Explicit = true)]
	public Task Canonical_GridFlip_FutureVsToday()
	{
		return MeasureAsync(GridOrientation.RowsAsSteps);
	}

	[AvaloniaFact(Explicit = true)]
	public Task Transposed_GridFlip_FutureVsToday()
	{
		return MeasureAsync(GridOrientation.ColumnsAsSteps);
	}

	private async Task MeasureAsync(GridOrientation incoming)
	{
		var futureFixture = await SeededFixtureAsync();
		var todayFixture = await SeededFixtureAsync();
		var future = new FutureFlip(futureFixture, incoming);
		var today = new TodayFlip(todayFixture, incoming);

		var rebuildSamples = new List<double>(MeasuredFlips);
		var attachSamples = new List<double>(MeasuredFlips);
		var futureSamples = new List<double>(MeasuredFlips);
		var todaySamples = new List<double>(MeasuredFlips);
		var coldFuture = (Rebuild: 0.0, Attach: 0.0);
		var coldToday = 0.0;

		for (var flip = 0; flip < WarmupFlips + MeasuredFlips; flip++)
		{
			(double Rebuild, double Attach) futureFlip;
			double todayFlip;
			if (flip % 2 == 0)
			{
				futureFlip = future.Run();
				todayFlip = today.Run();
			}
			else
			{
				todayFlip = today.Run();
				futureFlip = future.Run();
			}

			if (flip == 0)
			{
				coldFuture = futureFlip;
				coldToday = todayFlip;
			}
			else if (flip >= WarmupFlips)
			{
				rebuildSamples.Add(futureFlip.Rebuild);
				attachSamples.Add(futureFlip.Attach);
				futureSamples.Add(futureFlip.Rebuild + futureFlip.Attach);
				todaySamples.Add(todayFlip);
			}
		}

		var name = incoming == GridOrientation.ColumnsAsSteps ? "transposed" : "canonical";
		var totalCells = StepCount * futureFixture.RecipeMetadataRegistry.GetAllColumns().Count;
		var differences = futureSamples.Zip(todaySamples, (futureMs, todayMs) => futureMs - todayMs).ToList();
		var report = string.Join(
			Environment.NewLine,
			string.Create(CultureInfo.InvariantCulture, $"flip to {name}: {DateTime.Now:yyyy-MM-dd}, N={StepCount}"),
			string.Create(
				CultureInfo.InvariantCulture,
				$"marks: {future.MarkedRows} rows of {StepCount}, {future.MarkedCells} cells of {totalCells} ({100.0 * future.MarkedCells / totalCells:F1}%)"),
			string.Create(
				CultureInfo.InvariantCulture,
				$"cold view (flip 1): future rebuild+restore {coldFuture.Rebuild:F1} ms + attach+layout {coldFuture.Attach:F1} ms = {coldFuture.Rebuild + coldFuture.Attach:F1} ms; today {coldToday:F1} ms"),
			FormatPhase($"future rebuild+restore (median of {MeasuredFlips})", rebuildSamples),
			FormatPhase($"future attach+layout   (median of {MeasuredFlips})", attachSamples),
			FormatPhase($"future total           (median of {MeasuredFlips})", futureSamples),
			FormatPhase($"today                  (median of {MeasuredFlips})", todaySamples),
			FormatPhase($"future - today, paired (median of {MeasuredFlips})", differences),
			string.Create(CultureInfo.InvariantCulture, $"budget {FlipBudgetMilliseconds:F0} ms (printed, not asserted)"));
		_output.WriteLine(report);
		File.WriteAllText(Path.Combine(Path.GetTempPath(), $"semistep_grid_flip_probe_{name}.txt"), report);

		future.Close();
		today.Close();
		await futureFixture.DisposeAsync();
		await todayFixture.DisposeAsync();
	}

	private static async Task<UIFixture> SeededFixtureAsync()
	{
		var fixture = new UIFixture();
		await fixture.InitializeAsync(ConfigName);
		fixture.SeedRecipe(StepCount);

		return fixture;
	}

	private static GridOrientation Other(GridOrientation orientation)
	{
		return orientation == GridOrientation.ColumnsAsSteps ? GridOrientation.RowsAsSteps : GridOrientation.ColumnsAsSteps;
	}

	private static void LayOut(Window window)
	{
		window.UpdateLayout();
		Dispatcher.UIThread.RunJobs();
	}

	private static void CollectGarbage()
	{
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
	}

	private static string FormatPhase(string label, List<double> samples)
	{
		return string.Create(
			CultureInfo.InvariantCulture,
			$"{label}: {GridFlipScene.Median(samples),7:F1} ms  in order: {string.Join(" ", samples.Select(sample => sample.ToString("F0", CultureInfo.InvariantCulture)))}");
	}

	private sealed class FutureFlip
	{
		private readonly GridFlipScene _incoming;
		private readonly GridFlipScene _outgoing;
		private readonly Window _window;
		private readonly Recipe _recipe;
		private readonly ChangeMarkHistory _history = new(NullLogger<ChangeMarkHistory>.Instance);

		public FutureFlip(UIFixture fixture, GridOrientation incoming)
		{
			_incoming = GridFlipScene.Create(fixture, incoming);
			_outgoing = GridFlipScene.Create(fixture, Other(incoming));
			_window = GridFlipScene.ShowEmptyWindow(fixture);
			_recipe = fixture.Coordinator.CurrentRecipe;

			_incoming.Surface.Initialize();
			_outgoing.Surface.Initialize();
			MarkedCells = _outgoing.MarkEveryNthStep(MarkEveryNthStep);
			MarkedRows = _outgoing.MarkedRowCount();
			_history.Capture(_recipe, _outgoing.Rows());
		}

		public int MarkedRows { get; }

		public int MarkedCells { get; }

		public (double Rebuild, double Attach) Run()
		{
			_window.Content = _outgoing.View;
			LayOut(_window);
			CollectGarbage();

			var start = Stopwatch.GetTimestamp();
			_incoming.Surface.Initialize();
			_history.Restore(_recipe, _incoming.Rows());
			var rebuilt = Stopwatch.GetTimestamp();
			_window.Content = _incoming.View;
			LayOut(_window);
			var attached = Stopwatch.GetTimestamp();

			_incoming.MarkedRowCount().Should().Be(MarkedRows, "the history restores every captured mark on the rebuilt rows");
			_incoming.RealizedContainerCount().Should().BePositive("the layout pass realizes the visible steps");

			return (Stopwatch.GetElapsedTime(start, rebuilt).TotalMilliseconds,
				Stopwatch.GetElapsedTime(rebuilt, attached).TotalMilliseconds);
		}

		public void Close()
		{
			_window.Close();
			Dispatcher.UIThread.RunJobs();
		}
	}

	private sealed class TodayFlip
	{
		private readonly GridOrientation _incoming;
		private readonly ActiveRecipeGridSurface _router;
		private readonly RecipeGridHost _host;
		private readonly Window _window;

		public TodayFlip(UIFixture fixture, GridOrientation incoming)
		{
			_incoming = incoming;
			_router = fixture.CreateActiveSurface(fixture.AppConfiguration.GridStyle with { Orientation = Other(incoming) });
			_router.Initialize();
			GridFlipScene.MarkEveryNthStep(_router.CanonicalSurface.RecipeRows, MarkEveryNthStep);
			GridFlipScene.MarkEveryNthStep(
				[.. _router.TransposedSurface.StepColumns.Select(column => column.Row)],
				MarkEveryNthStep);

			_window = GridFlipScene.ShowEmptyWindow(fixture);
			_host = new RecipeGridHost { DataContext = _router };
			_window.Content = _host;
			LayOut(_window);
		}

		// The first call flips into the never-shown view; every later call first flips back, untimed.
		public double Run()
		{
			if (_router.Orientation == _incoming)
			{
				_router.ToggleOrientation();
				LayOut(_window);
			}

			CollectGarbage();

			var start = Stopwatch.GetTimestamp();
			_router.ToggleOrientation();
			LayOut(_window);
			var milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

			_host.Content.Should().BeAssignableTo(
				_incoming == GridOrientation.ColumnsAsSteps ? typeof(TransposedRecipeGridView) : typeof(CanonicalRecipeGridView),
				"the host shows the view of the toggled orientation");

			return milliseconds;
		}

		public void Close()
		{
			_window.Close();
			Dispatcher.UIThread.RunJobs();
		}
	}
}
