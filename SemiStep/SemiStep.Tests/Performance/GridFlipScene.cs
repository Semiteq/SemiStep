using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

using SemiStep.Core.Configuration;
using SemiStep.Tests.UI.Helpers;
using SemiStep.Tests.UI.RecipeGrid.Transposed;

using SemiStep.UI.RecipeGrid;
using SemiStep.UI.RecipeGrid.Transposed;
using SemiStep.UI.Styles;

namespace SemiStep.Tests.Performance;

// One orientation's surface and view, held the way RecipeGridHost holds them: the view keeps its DataContext
// while it is detached from the window.
internal sealed class GridFlipScene
{
	private const int WindowWidth = 1600;
	private const int WindowHeight = 900;

	private readonly Func<IReadOnlyList<RecipeRowViewModel>> _rows;
	private readonly Func<int> _realizedContainerCount;
	private readonly Action<int, string> _clearCellMark;

	private GridFlipScene(
		string name,
		IRecipeGridSurface surface,
		Control view,
		Func<IReadOnlyList<RecipeRowViewModel>> rows,
		Func<int> realizedContainerCount,
		Action<int, string> clearCellMark)
	{
		Name = name;
		Surface = surface;
		View = view;
		_rows = rows;
		_realizedContainerCount = realizedContainerCount;
		_clearCellMark = clearCellMark;
	}

	public string Name { get; }

	public IRecipeGridSurface Surface { get; }

	public Control View { get; }

	public static GridFlipScene Create(UIFixture fixture, GridOrientation orientation)
	{
		return orientation == GridOrientation.ColumnsAsSteps
			? CreateTransposed(fixture)
			: CreateCanonical(fixture);
	}

	public static Window ShowEmptyWindow(UIFixture fixture)
	{
		var window = new Window { Width = WindowWidth, Height = WindowHeight };
		CellPaletteInstaller.Install(window.Resources, fixture.AppConfiguration.GridStyle);
		window.Show();
		Dispatcher.UIThread.RunJobs();

		return window;
	}

	public static double Median(IReadOnlyList<double> samples)
	{
		var sorted = samples.Order().ToList();
		var middle = sorted.Count / 2;

		return sorted.Count % 2 == 1
			? sorted[middle]
			: (sorted[middle - 1] + sorted[middle]) / 2.0;
	}

	public IReadOnlyList<RecipeRowViewModel> Rows()
	{
		return _rows();
	}

	public int RealizedContainerCount()
	{
		return _realizedContainerCount();
	}

	/// <summary>The clear the router forwards to this surface after the other surface cleared a cell's mark.</summary>
	public void ClearCellMark(int stepIndex, string columnKey)
	{
		_clearCellMark(stepIndex, columnKey);
	}

	/// <summary>Marks every property cell of every n-th step, as an undo or a PLC take leaves them; returns the marked cell count.</summary>
	public int MarkEveryNthStep(int n)
	{
		return MarkEveryNthStep(Rows(), n);
	}

	public static int MarkEveryNthStep(IReadOnlyList<RecipeRowViewModel> rows, int n)
	{
		var markedCells = 0;
		for (var i = 0; i < rows.Count; i += n)
		{
			var keys = rows[i].CurrentStep.Properties.Keys.Select(key => key.Value).ToList();
			rows[i].MarkChanged(keys);
			markedCells += keys.Count;
		}

		return markedCells;
	}

	public int MarkedRowCount()
	{
		return Rows().Count(row => row.ChangedColumns.Count > 0);
	}

	private static GridFlipScene CreateCanonical(UIFixture fixture)
	{
		var surface = fixture.CreateCanonicalSurface();
		var view = new CanonicalRecipeGridView { DataContext = surface };
		var dataGrid = view.FindControl<DataGrid>("RecipeGrid")
			?? throw new InvalidOperationException("CanonicalRecipeGridView is missing its RecipeGrid anchor.");

		return new GridFlipScene(
			"canonical",
			surface,
			view,
			() => surface.RecipeRows,
			() => dataGrid.GetVisualDescendants().OfType<DataGridRow>().Count(),
			surface.ClearCellMark);
	}

	private static GridFlipScene CreateTransposed(UIFixture fixture)
	{
		var surface = fixture.CreateTransposedSurface();
		var view = new TransposedRecipeGridView { DataContext = surface };
		var stepListBox = view.FindControl<TransposedStepListBox>("StepListBox")
			?? throw new InvalidOperationException("TransposedRecipeGridView is missing its StepListBox anchor.");
		stepListBox.UseTransposedColumnsPanel();

		return new GridFlipScene(
			"transposed",
			surface,
			view,
			() => [.. surface.StepColumns.Select(column => column.Row)],
			() => stepListBox.GetRealizedContainers()?.Count() ?? 0,
			surface.ClearCellMark);
	}
}
