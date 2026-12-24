using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using AwesomeAssertions;

using SemiStep.Tests.UI.Helpers;
using SemiStep.Tests.UI.RecipeGrid.Transposed;

using SemiStep.UI.RecipeGrid;
using SemiStep.UI.RecipeGrid.Transposed;
using SemiStep.UI.Styles;

using Xunit;

namespace SemiStep.Tests.UI.RecipeGrid;

[Trait("Component", "UI")]
[Trait("Area", "RecipeGrid")]
[Trait("Category", "Integration")]
public sealed class VariantSurfaceDisplayTests : IAsyncLifetime
{
	private const string VariantConfig = "Standalone/VariantPressure";
	private const int PressureActionId = 600;
	private const int EqualDefaultActionId = 601;
	private const string SelectorKey = "pressure_source";
	private const string SharedKey = "pressure_value";
	private const string OrangeHex = "#FFCC80";

	private readonly UIFixture _fixture = new();
	private Window? _window;
	private CanonicalRecipeGridSurface? _canonical;
	private TransposedRecipeGridSurface? _transposed;
	private DataGrid? _dataGrid;
	private TransposedStepListBox? _stepListBox;

	public async ValueTask InitializeAsync()
	{
		await _fixture.InitializeAsync(VariantConfig);
	}

	public ValueTask DisposeAsync()
	{
		_window?.Close();
		return _fixture.DisposeAsync();
	}

	[AvaloniaFact]
	public void CanonicalSwitch_UpdatesUnitAndValueLive_MarksOnlyValue_AndUndoRedoRestoresBoth()
	{
		_fixture.Coordinator.AppendStep(PressureActionId);
		var surface = _fixture.CreateCanonicalSurface();
		surface.Initialize();
		_canonical = surface;
		ShowCanonical();

		var percentUnits = _fixture.RecipeMetadataRegistry.GetProperty("percent").Value.Units;
		var pressureUnits = _fixture.RecipeMetadataRegistry.GetProperty("pressure_pa").Value.Units;
		AssertCanonicalCell("50", percentUnits, marked: false);
		HexOf(CanonicalCell(SelectorKey).Background).Should().NotBe(OrangeHex);

		CurrentRow().SetPropertyValue(SelectorKey, "2");
		Dispatcher.UIThread.RunJobs();

		AssertCanonicalCell("1000", pressureUnits, marked: true);
		CurrentRow().IsChanged(SharedKey).Should().BeTrue();
		CurrentRow().IsChanged(SelectorKey).Should().BeFalse("selector mark must be cleared after selector edit");
		HexOf(CanonicalCell(SelectorKey).Background).Should().NotBe(OrangeHex);

		_fixture.Coordinator.Undo();
		Dispatcher.UIThread.RunJobs();

		CurrentRow().GetPropertyValue(SelectorKey).Should().Be(1);
		AssertCanonicalCell("50", percentUnits, marked: false);

		_fixture.Coordinator.Redo();
		Dispatcher.UIThread.RunJobs();

		AssertCanonicalCell("1000", pressureUnits, marked: true);
	}

	[AvaloniaFact]
	public void TransposedSwitch_UpdatesCellUnitsAndDisplayText_MarksOnlyValue_AndUndoRedoRestoresBoth()
	{
		_fixture.Coordinator.AppendStep(PressureActionId);
		var surface = _fixture.CreateTransposedSurface();
		surface.Initialize();
		_transposed = surface;
		ShowTransposed();

		var percentUnits = _fixture.RecipeMetadataRegistry.GetProperty("percent").Value.Units;
		var pressureUnits = _fixture.RecipeMetadataRegistry.GetProperty("pressure_pa").Value.Units;
		AssertTransposedCell("50", percentUnits, marked: false);

		CurrentTransposedCell(SelectorKey).Value = "2";
		Dispatcher.UIThread.RunJobs();

		CurrentTransposedCell(SharedKey).Units.Should().Be(pressureUnits);
		CurrentTransposedCell(SharedKey).FormatKind.Should().Be("numeric");
		AssertTransposedCell("1000", pressureUnits, marked: true);
		CurrentRow().IsChanged(SharedKey).Should().BeTrue();
		CurrentRow().IsChanged(SelectorKey).Should().BeFalse();
		HexOf(TransposedCell(SelectorKey).Background).Should().NotBe(OrangeHex);

		_fixture.Coordinator.Undo();
		Dispatcher.UIThread.RunJobs();

		CurrentRow().GetPropertyValue(SelectorKey).Should().Be(1);
		CurrentTransposedCell(SharedKey).Units.Should().Be(percentUnits);
		AssertTransposedCell("50", percentUnits, marked: false);

		_fixture.Coordinator.Redo();
		Dispatcher.UIThread.RunJobs();

		CurrentTransposedCell(SharedKey).Units.Should().Be(pressureUnits);
		AssertTransposedCell("1000", pressureUnits, marked: true);
	}

	[AvaloniaFact]
	public void EqualDefaultSwitch_50To50_ChangesUnitWithoutOrangeMark()
	{
		_fixture.Coordinator.AppendStep(EqualDefaultActionId);
		var surface = _fixture.CreateCanonicalSurface();
		surface.Initialize();
		_canonical = surface;
		ShowCanonical();
		var before = CurrentRow().CurrentStep;
		var percentUnits = _fixture.RecipeMetadataRegistry.GetProperty("percent").Value.Units;
		var pressureUnits = _fixture.RecipeMetadataRegistry.GetProperty("pressure_pa").Value.Units;
		AssertCanonicalCell("50", percentUnits, marked: false);

		CurrentRow().SetPropertyValue(SelectorKey, "2");
		Dispatcher.UIThread.RunJobs();

		CurrentRow().GetPropertyValue(SharedKey).Should().Be(50f);
		RecipeRowViewModel.ChangedValueKeys(before, CurrentRow().CurrentStep).Should().NotContain(SharedKey);
		CurrentRow().IsChanged(SharedKey).Should().BeFalse();
		AssertCanonicalCell("50", pressureUnits, marked: false);
	}

	private RecipeRowViewModel CurrentRow()
	{
		return _canonical is not null
			? _canonical.RecipeRows.Single()
			: _transposed!.StepColumns.Single().Row;
	}

	private ParameterCellViewModel CurrentTransposedCell(string parameterKey)
	{
		return _transposed!.StepColumns.Single().Cells.Single(cell => cell.Descriptor.ParameterKey == parameterKey);
	}

	private void ShowCanonical()
	{
		_window = CreatePaletteWindow();
		var view = new CanonicalRecipeGridView { DataContext = _canonical };
		_window.Content = view;
		_window.Show();
		Dispatcher.UIThread.RunJobs();
		_dataGrid = view.FindControl<DataGrid>("RecipeGrid");
	}

	private void ShowTransposed()
	{
		_window = CreatePaletteWindow();
		var view = new TransposedRecipeGridView { DataContext = _transposed };
		_window.Content = view;
		var stepListBox = view.FindControl<TransposedStepListBox>("StepListBox")
			?? throw new InvalidOperationException("StepListBox was not found on the transposed view.");
		stepListBox.UseTransposedColumnsPanel();
		_stepListBox = stepListBox;
		_window.Show();
		Dispatcher.UIThread.RunJobs();
	}

	private Window CreatePaletteWindow()
	{
		var window = new Window { Width = 1600, Height = 600 };
		CellPaletteInstaller.Install(window.Resources, _fixture.AppConfiguration.GridStyle);
		return window;
	}

	private void AssertCanonicalCell(string expectedValue, string? expectedUnit, bool marked)
	{
		var cell = CanonicalCell(SharedKey);
		ValueBlock(cell).Text.Should().Be(expectedValue);
		UnitBlock(cell).Text.Should().Be(expectedUnit);
		IsOrange(cell.Background).Should().Be(marked);
	}

	private void AssertTransposedCell(string expectedValue, string? expectedUnit, bool marked)
	{
		var cell = TransposedCell(SharedKey);
		ValueBlock(cell).Text.Should().Be(expectedValue);
		UnitBlock(cell).Text.Should().Be(expectedUnit);
		IsOrange(cell.Background).Should().Be(marked);
	}

	private static bool IsOrange(IBrush? background)
	{
		return string.Equals(HexOf(background), OrangeHex, StringComparison.Ordinal);
	}

	private DataGridCell CanonicalCell(string columnKey)
	{
		var column = _dataGrid!.Columns.Single(candidate => Equals(candidate.Tag, columnKey));
		var content = column.GetCellContent(CurrentRow())
			?? throw new InvalidOperationException($"Column {columnKey} is not realised.");
		return content.FindAncestorOfType<DataGridCell>() ?? (DataGridCell)content;
	}

	private Border TransposedCell(string parameterKey)
	{
		var container = (ListBoxItem)_stepListBox!.ContainerFromIndex(0)!;
		return container.GetVisualDescendants()
			.OfType<Border>()
			.Single(border => border.Classes.Contains("transposed-cell")
				&& border.DataContext is ParameterCellViewModel cell
				&& cell.Descriptor.ParameterKey == parameterKey);
	}

	private static TextBlock ValueBlock(Control cell)
	{
		return cell.GetSelfAndVisualDescendants().OfType<TextBlock>()
			.First(text => text.Classes.Contains(TextCellLayout.ValueClass));
	}

	private static TextBlock UnitBlock(Control cell)
	{
		return cell.GetSelfAndVisualDescendants().OfType<TextBlock>()
			.First(text => text.Classes.Contains(TextCellLayout.UnitClass));
	}

	private static string HexOf(IBrush? brush)
	{
		var color = brush.Should().BeAssignableTo<ISolidColorBrush>().Subject.Color;
		return $"#{color.R:X2}{color.G:X2}{color.B:X2}";
	}
}
