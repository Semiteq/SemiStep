using System.Diagnostics;
using System.Globalization;

using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;

using AwesomeAssertions;

using SemiStep.Core.Configuration;
using SemiStep.Tests.UI.Helpers;

using SemiStep.UI.RecipeGrid;
using SemiStep.UI.RecipeGrid.Transposed;
using SemiStep.UI.Styles;

using Xunit;

namespace SemiStep.Tests.Performance;

// Record-only: the flip into one orientation at 1,000 steps through the router and the real RecipeGridHost: commit
// signal, mark capture, release of the outgoing rows, rebuild of the incoming ones, mark restore, the Content swap
// and one layout pass. Milliseconds are printed against the flip budget, never asserted.
[Trait("Category", "Performance")]
[Trait("Component", "UI")]
[Trait("Area", "RecipeGrid")]
public sealed class GridFlipProbe(ITestOutputHelper output)
{
	private const string ConfigName = "WithGroups";
	private const int StepCount = 1000;
	private const int MarkedStepInterval = 5;
	private const int WarmupFlips = 3;
	private const int MeasuredFlips = 15;
	private const int WindowWidth = 1600;
	private const int WindowHeight = 900;
	private const double FlipBudgetMilliseconds = 500;

	private readonly ITestOutputHelper _output = output;

	[AvaloniaFact(Explicit = true)]
	public Task Canonical_GridFlip()
	{
		return MeasureAsync(GridOrientation.RowsAsSteps);
	}

	[AvaloniaFact(Explicit = true)]
	public Task Transposed_GridFlip()
	{
		return MeasureAsync(GridOrientation.ColumnsAsSteps);
	}

	private async Task MeasureAsync(GridOrientation incoming)
	{
		var fixture = new UIFixture();
		await fixture.InitializeAsync(ConfigName);
		fixture.SeedRecipe(StepCount);

		var router = fixture.CreateActiveSurface(
			fixture.AppConfiguration.GridStyle with { Orientation = Other(incoming) });
		router.Initialize();
		var markedCells = MarkEveryNthStep(ActiveRows(router));
		var markedRows = MarkedRowCount(router);

		var window = new Window { Width = WindowWidth, Height = WindowHeight };
		CellPaletteInstaller.Install(window.Resources, fixture.AppConfiguration.GridStyle);
		var host = new RecipeGridHost { DataContext = router };
		window.Content = host;
		window.Show();
		LayOut(window);

		var samples = new List<double>(MeasuredFlips);
		var cold = 0.0;
		for (var flip = 0; flip < WarmupFlips + MeasuredFlips; flip++)
		{
			if (router.Orientation == incoming)
			{
				router.ToggleOrientation();
				LayOut(window);
			}

			CollectGarbage();

			var start = Stopwatch.GetTimestamp();
			router.ToggleOrientation();
			LayOut(window);
			var milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

			var expectedView = incoming == GridOrientation.ColumnsAsSteps
				? typeof(TransposedRecipeGridView)
				: typeof(CanonicalRecipeGridView);
			host.Content.Should().BeAssignableTo(expectedView, "the host shows the view of the toggled orientation");
			MarkedRowCount(router).Should().Be(markedRows, "the flip carries every mark to the rebuilt rows");
			RealizedContainerCount(host).Should().BePositive("the layout pass realizes the visible steps");

			if (flip == 0)
			{
				cold = milliseconds;
			}
			else if (flip >= WarmupFlips)
			{
				samples.Add(milliseconds);
			}
		}

		var name = incoming == GridOrientation.ColumnsAsSteps ? "transposed" : "canonical";
		var totalCells = StepCount * fixture.RecipeMetadataRegistry.GetAllColumns().Count;
		var median = Median(samples);
		var verdict = median <= FlipBudgetMilliseconds ? "inside" : "OVER";
		var inOrder = string.Join(" ", samples.Select(sample => sample.ToString("F0", CultureInfo.InvariantCulture)));
		var report = string.Join(
			Environment.NewLine,
			string.Create(CultureInfo.InvariantCulture, $"flip to {name}: {DateTime.Now:yyyy-MM-dd}, N={StepCount}"),
			string.Create(
				CultureInfo.InvariantCulture,
				$"marks: {markedRows} rows of {StepCount}, {markedCells} cells of {totalCells}"
				+ $" ({100.0 * markedCells / totalCells:F1}%)"),
			string.Create(CultureInfo.InvariantCulture, $"cold view (flip 1): {cold:F1} ms"),
			string.Create(
				CultureInfo.InvariantCulture,
				$"flip (median of {MeasuredFlips}): {median,7:F1} ms  in order: {inOrder}"),
			string.Create(
				CultureInfo.InvariantCulture,
				$"budget {FlipBudgetMilliseconds:F0} ms: {verdict} (printed, not asserted)"));
		_output.WriteLine(report);
		File.WriteAllText(Path.Combine(Path.GetTempPath(), $"semistep_grid_flip_probe_{name}.txt"), report);

		window.Close();
		Dispatcher.UIThread.RunJobs();
		await fixture.DisposeAsync();
	}

	private static GridOrientation Other(GridOrientation orientation)
	{
		return orientation == GridOrientation.ColumnsAsSteps ? GridOrientation.RowsAsSteps : GridOrientation.ColumnsAsSteps;
	}

	private static IReadOnlyList<RecipeRowViewModel> ActiveRows(ActiveRecipeGridSurface router)
	{
		return router.Orientation == GridOrientation.ColumnsAsSteps
			? [.. router.TransposedSurface.StepColumns.Select(column => column.Row)]
			: router.CanonicalSurface.RecipeRows;
	}

	// Every property cell of every n-th step, as an undo or a PLC take leaves them; returns the marked cell count.
	private static int MarkEveryNthStep(IReadOnlyList<RecipeRowViewModel> rows)
	{
		var markedCells = 0;
		for (var i = 0; i < rows.Count; i += MarkedStepInterval)
		{
			var keys = rows[i].CurrentStep.Properties.Keys.Select(key => key.Value).ToList();
			rows[i].MarkChanged(keys);
			markedCells += keys.Count;
		}

		return markedCells;
	}

	private static int MarkedRowCount(ActiveRecipeGridSurface router)
	{
		return ActiveRows(router).Count(row => row.ChangedColumns.Count > 0);
	}

	private static int RealizedContainerCount(RecipeGridHost host)
	{
		return host.Content switch
		{
			TransposedRecipeGridView view =>
				view.FindControl<TransposedStepListBox>("StepListBox")?.GetRealizedContainers()?.Count() ?? 0,
			Control view => view.GetVisualDescendants().OfType<DataGridRow>().Count(),
			_ => 0,
		};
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

	private static double Median(IReadOnlyList<double> samples)
	{
		var sorted = samples.Order().ToList();
		var middle = sorted.Count / 2;

		return sorted.Count % 2 == 1
			? sorted[middle]
			: (sorted[middle - 1] + sorted[middle]) / 2.0;
	}
}
