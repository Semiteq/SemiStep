using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

using SemiStep.Tests.UI.Helpers;

using SemiStep.UI.RecipeGrid;
using SemiStep.UI.RecipeGrid.Transposed;

namespace SemiStep.Tests.UI.RecipeGrid.Transposed;

public sealed class TransposedRecipeGridViewContractTests : RecipeGridViewContractTests
{
	private ListBox _stepListBox = null!;

	private TransposedRecipeGridSurface TransposedSurface => (TransposedRecipeGridSurface)Surface;

	protected override IRecipeGridSurface CreateSurface(UIFixture fixture)
	{
		return fixture.CreateTransposedSurface();
	}

	private protected override IRecipeGridView CreateView(IRecipeGridSurface surface)
	{
		var view = new TransposedRecipeGridView { DataContext = surface };
		_stepListBox = view.FindControl<ListBox>("StepListBox")!;
		_stepListBox.UseTransposedColumnsPanel();

		return view;
	}

	protected override RecipeRowViewModel RowAt(int stepIndex)
	{
		return TransposedSurface.StepColumns[stepIndex].Row;
	}

	protected override IReadOnlyList<int> NativeSelectedStepIndices()
	{
		return [.. _stepListBox.Selection.SelectedIndexes];
	}

	protected override void AddToNativeSelection(int stepIndex)
	{
		_stepListBox.SelectedItems!.Add(TransposedSurface.StepColumns[stepIndex]);
	}

	protected override Point CellPressPoint(int stepIndex, string columnKey)
	{
		return CellBorder(stepIndex, columnKey).TranslatePoint(new Point(3, 3), Window)!.Value;
	}

	protected override void FocusCellForTyping(int stepIndex, string columnKey)
	{
		CellBorder(stepIndex, columnKey)
			.GetVisualDescendants()
			.OfType<TransposedTextCellPresenter>()
			.Single()
			.Focus();
	}

	private Border CellBorder(int stepIndex, string columnKey)
	{
		var container = (ListBoxItem)_stepListBox.ContainerFromIndex(stepIndex)!;

		return container.GetVisualDescendants()
			.OfType<Border>()
			.Single(border => border.Classes.Contains("transposed-cell")
				&& border.DataContext is ParameterCellViewModel cell
				&& cell.Descriptor.ParameterKey == columnKey);
	}
}
