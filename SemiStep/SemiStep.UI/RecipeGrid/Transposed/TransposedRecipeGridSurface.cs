using System.Collections.ObjectModel;
using System.Reactive.Concurrency;

using Microsoft.Extensions.Logging;

using SemiStep.Core.Configuration;
using SemiStep.Core.Recipes;

using SemiStep.UI.Coordinator;
using SemiStep.UI.MessageService;

namespace SemiStep.UI.RecipeGrid.Transposed;

public class TransposedRecipeGridSurface(
	RecipeCoordinator coordinator,
	RecipeRunStateHolder runStateHolder,
	RecipeEditGate editGate,
	RecipeMetadataRegistry recipeMetadataRegistry,
	ComboBoxItemsProvider comboBoxItemsProvider,
	GridStyleOptions gridStyle,
	MessagePanelViewModel messagePanel,
	ChangeMarkClearBroadcaster changeMarkClearBroadcaster,
	IScheduler scheduler,
	ILogger<TransposedRecipeGridSurface> logger)
	: RecipeGridSurfaceBase<StepColumnViewModel>(
		coordinator,
		runStateHolder,
		editGate,
		recipeMetadataRegistry,
		messagePanel,
		changeMarkClearBroadcaster,
		scheduler,
		logger)
{
	// Field initializers run before the base constructor subscribes to coordinator events,
	// so a callback can never observe a half-constructed surface.
	private readonly ParameterCellViewModelFactory _parameterCellViewModelFactory =
		new(recipeMetadataRegistry, comboBoxItemsProvider);

	public GridStyleOptions GridStyle { get; } = gridStyle;

	public IReadOnlyList<ParameterDescriptor> ParameterDescriptors { get; } =
		ParameterDescriptor.BuildFromRegistry(recipeMetadataRegistry);

	public ObservableCollection<StepColumnViewModel> StepColumns => Items;

	internal ColumnWidthCalculator WidthCalculator { get; } = new(recipeMetadataRegistry, gridStyle);

	protected override RecipeRowViewModel RowOf(StepColumnViewModel item)
	{
		return item.Row;
	}

	protected override StepColumnViewModel CreateItem(int stepNumber, Step step, ActionDefinition action)
	{
		return new StepColumnViewModel(
			stepNumber,
			step,
			action,
			RecipeMetadataRegistry,
			comboBoxItemsProvider,
			ParameterDescriptors,
			_parameterCellViewModelFactory.Create);
	}
}
