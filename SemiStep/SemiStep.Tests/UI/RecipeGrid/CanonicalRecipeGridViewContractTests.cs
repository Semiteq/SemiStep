using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

using SemiStep.Tests.UI.Helpers;

using SemiStep.UI.RecipeGrid;

namespace SemiStep.Tests.UI.RecipeGrid;

public sealed class CanonicalRecipeGridViewContractTests : RecipeGridViewContractTests
{
	private DataGrid _dataGrid = null!;

	private CanonicalRecipeGridSurface CanonicalSurface => (CanonicalRecipeGridSurface)Surface;

	protected override IRecipeGridSurface CreateSurface(UIFixture fixture)
	{
		return fixture.CreateCanonicalSurface();
	}

	private protected override IRecipeGridView CreateView(IRecipeGridSurface surface)
	{
		var view = new CanonicalRecipeGridView { DataContext = surface };
		_dataGrid = view.FindControl<DataGrid>("RecipeGrid")!;

		return view;
	}

	protected override RecipeRowViewModel RowAt(int stepIndex)
	{
		return CanonicalSurface.RecipeRows[stepIndex];
	}

	protected override IReadOnlyList<int> NativeSelectedStepIndices()
	{
		return [.. _dataGrid.SelectedItems
			.OfType<RecipeRowViewModel>()
			.Select(CanonicalSurface.RecipeRows.IndexOf)
			.Order()];
	}

	protected override void AddToNativeSelection(int stepIndex)
	{
		_dataGrid.SelectedItems.Add(CanonicalSurface.RecipeRows[stepIndex]);
	}

	protected override Point CellPressPoint(int stepIndex, string columnKey)
	{
		var cell = Column(columnKey).GetCellContent(RowAt(stepIndex))!.FindAncestorOfType<DataGridCell>()!;

		return cell.TranslatePoint(new Point(cell.Bounds.Width / 2, cell.Bounds.Height / 2), Window)!.Value;
	}

	protected override void FocusCellForTyping(int stepIndex, string columnKey)
	{
		DataGridTestHelper.SetCurrentCell(_dataGrid, stepIndex, Column(columnKey));
	}

	private DataGridColumn Column(string columnKey)
	{
		return _dataGrid.Columns.Single(column => Equals(column.Tag, columnKey));
	}
}
