using System.Collections.ObjectModel;
using System.Reactive.Concurrency;

using Microsoft.Extensions.Logging;

using SemiStep.Core.Recipes;

using SemiStep.UI.Coordinator;
using SemiStep.UI.MessageService;

namespace SemiStep.UI.RecipeGrid;

public class CanonicalRecipeGridSurface(
	RecipeCoordinator coordinator,
	RecipeRunStateHolder runStateHolder,
	RecipeEditGate editGate,
	RecipeMetadataRegistry recipeMetadataRegistry,
	ComboBoxItemsProvider comboBoxItemsProvider,
	ColumnBuilder columnBuilder,
	MessagePanelViewModel messagePanel,
	ChangeMarkClearBroadcaster changeMarkClearBroadcaster,
	IScheduler scheduler,
	ILogger<CanonicalRecipeGridSurface> logger)
	: RecipeGridSurfaceBase<RecipeRowViewModel>(
		coordinator,
		runStateHolder,
		editGate,
		recipeMetadataRegistry,
		messagePanel,
		changeMarkClearBroadcaster,
		scheduler,
		logger)
{
	public ColumnBuilder ColumnBuilder { get; } = columnBuilder;

	public ObservableCollection<RecipeRowViewModel> RecipeRows => Items;

	protected override RecipeRowViewModel RowOf(RecipeRowViewModel item)
	{
		return item;
	}

	protected override RecipeRowViewModel CreateItem(int stepNumber, Step step, ActionDefinition action)
	{
		var inapplicableColumns = RecipeRowViewModel.BuildInapplicableColumns(action, step, RecipeMetadataRegistry);

		return new RecipeRowViewModel(
			stepNumber,
			step,
			action,
			RecipeMetadataRegistry,
			comboBoxItemsProvider,
			inapplicableColumns);
	}
}
