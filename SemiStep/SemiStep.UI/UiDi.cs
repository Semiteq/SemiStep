using Microsoft.Extensions.DependencyInjection;

using ReactiveUI;

using SemiStep.Core.Configuration;

using SemiStep.UI.Clipboard;
using SemiStep.UI.Coordinator;
using SemiStep.UI.MainWindow;
using SemiStep.UI.MessageService;
using SemiStep.UI.Plc;
using SemiStep.UI.RecipeFile;
using SemiStep.UI.RecipeGrid;
using SemiStep.UI.RecipeGrid.Transposed;
using SemiStep.UI.ShutdownService;
using SemiStep.UI.StyleEditor;

namespace SemiStep.UI;

public static class UiDi
{
	public static IServiceCollection AddUi(this IServiceCollection services)
	{
		services.AddSingleton(sp => sp.GetRequiredService<AppConfiguration>().GridStyle);
		services.AddSingleton<IGridStyleEditorFacade, GridStyleEditorFacade>();
		services.AddSingleton(_ => RxSchedulers.MainThreadScheduler);
		services.AddSingleton<MessagePanelViewModel>();
		services.AddSingleton<AppFlows>();
		services.AddSingleton<RecipeEditGate>();
		services.AddSingleton<RecipeCoordinator>();
		services.AddSingleton<PlcUiAdapter>();
		services.AddSingleton<RecipeRunStateHolder>();
		services.AddSingleton<ChangeMarkClearBroadcaster>();
		services.AddSingleton<ComboBoxItemsProvider>();
		services.AddSingleton<CanonicalRecipeGridSurface>();
		services.AddSingleton<TransposedRecipeGridSurface>();
		services.AddSingleton<ActiveRecipeGridSurface>();
		services.AddSingleton<IRecipeGridSurface>(
			provider => provider.GetRequiredService<ActiveRecipeGridSurface>());
		services.AddSingleton<RecipeCommandsViewModel>();
		services.AddSingleton<ClipboardViewModel>();
		services.AddSingleton<RecipeFileViewModel>();
		services.AddSingleton<ColumnBuilder>();
		services.AddSingleton<PlcMonitorViewModel>();
		services.AddSingleton<PlcRecipeTake>();
		services.AddSingleton<PlcConflictFlow>();
		services.AddSingleton<PlcExitCheck>();
		services.AddSingleton<ExitFlow>();
		services.AddSingleton<MainWindowViewModel>();
		services.AddTransient<GridStyleEditorViewModel>();
		services.AddSingleton<Func<GridStyleEditorViewModel>>(
			sp => sp.GetRequiredService<GridStyleEditorViewModel>);

		return services;
	}
}
