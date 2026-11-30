using Avalonia.Headless.XUnit;

using AwesomeAssertions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using SemiStep.Core.Configuration;
using SemiStep.Core.Configuration.Facade;
using SemiStep.Core.Plc;
using SemiStep.Core.Plc.Sync.Ownership;
using SemiStep.Core.Recipes;
using SemiStep.Core.Recipes.Analysis.Warnings;
using SemiStep.Core.Recipes.Clipboard;
using SemiStep.Core.Recipes.Import;
using SemiStep.Tests.Core.Helpers;
using SemiStep.Tests.Helpers;

using SemiStep.UI.Coordinator;
using SemiStep.UI.MessageService;

using Xunit;

namespace SemiStep.Tests.UI;

[Trait("Component", "UI")]
[Trait("Area", "Coordinator")]
[Trait("Category", "Integration")]
public sealed class RecipeCoordinatorSaveGateTests
{
	private const string TempFilePrefix = "SemiStep.CoordinatorSaveGate";

	[AvaloniaFact]
	public async Task Save_RecipeWithUnclosedLoop_SavesAndReopensWithSameWarnings()
	{
		var warnings = await SaveAndReopenAsync(driver => driver.AddWait(1f).AddFor(3).AddWait(1f));

		warnings.Should().Equal((typeof(UnclosedForLoopWarning), 2));
	}

	[AvaloniaFact]
	public async Task Save_RecipeWithUnmatchedLoopEnd_SavesAndReopensWithSameWarnings()
	{
		var warnings = await SaveAndReopenAsync(driver => driver.AddWait(1f).AddEndFor());

		warnings.Should().Equal((typeof(UnmatchedEndForWarning), 2));
	}

	[AvaloniaFact]
	public async Task Open_SavedRecipeWithWarnings_NotifiesSyncServiceAsInvalid()
	{
		var tempFilePath = NewTempFilePath();
		var saving = await BuildCoordinatorAsync();
		var reopening = await BuildCoordinatorAsync();

		try
		{
			new RecipeTestDriver(saving.Session).AddFor(3).AddWait(1f);
			(await saving.Coordinator.SaveRecipeAsync(tempFilePath)).EnsureSuccess("Saving the defective recipe");

			reopening.SyncService.SetSyncEnabled(true);
			(await reopening.Coordinator.LoadRecipeAsync(tempFilePath)).EnsureSuccess("Opening the saved recipe");

			reopening.SyncService.NotifyRecipeChangedCalls.Should().NotBeEmpty(
				"opening a recipe with sync on hands it to the PLC sync service");
			var lastNotification = reopening.SyncService.NotifyRecipeChangedCalls[^1];
			lastNotification.Recipe.StepCount.Should().Be(2);
			lastNotification.IsValid.Should().BeFalse(
				"a recipe with warnings saves to a file but must not be written to the PLC");
		}
		finally
		{
			saving.Dispose();
			reopening.Dispose();
			DeleteIfExists(tempFilePath);
		}
	}

	private static async Task<List<(Type Type, int StepNumber)>> SaveAndReopenAsync(
		Action<RecipeTestDriver> buildDefectiveRecipe)
	{
		var tempFilePath = NewTempFilePath();
		var saving = await BuildCoordinatorAsync();
		var reopening = await BuildCoordinatorAsync();

		try
		{
			buildDefectiveRecipe(new RecipeTestDriver(saving.Session));
			saving.Session.IsValid.Should().BeFalse("the fixture recipe carries a loop warning");
			var savedWarnings = LoopWarnings(saving.Session);

			var saveResult = await saving.Coordinator.SaveRecipeAsync(tempFilePath);

			saveResult.IsSuccess.Should().BeTrue("a recipe with warnings must save");
			File.Exists(tempFilePath).Should().BeTrue();
			saving.Session.IsDirty.Should().BeFalse("a successful save marks the recipe saved");

			var loadResult = await reopening.Coordinator.LoadRecipeAsync(tempFilePath);

			loadResult.IsSuccess.Should().BeTrue("the saved file must open again");
			reopening.Session.Current.StepCount.Should().Be(saving.Session.Current.StepCount);
			reopening.Panel.WarningCount.Should().Be(1, "the reopened recipe shows its one loop warning");
			var reopenedWarnings = LoopWarnings(reopening.Session);
			reopenedWarnings.Should().Equal(savedWarnings);

			return reopenedWarnings;
		}
		finally
		{
			saving.Dispose();
			reopening.Dispose();
			DeleteIfExists(tempFilePath);
		}
	}

	private static List<(Type Type, int StepNumber)> LoopWarnings(RecipeSession session)
	{
		var unclosed = session.Snapshot.Reasons.OfType<UnclosedForLoopWarning>()
			.Select(warning => (warning.GetType(), warning.StepNumber));
		var unmatched = session.Snapshot.Reasons.OfType<UnmatchedEndForWarning>()
			.Select(warning => (warning.GetType(), warning.StepNumber));

		return [.. unclosed, .. unmatched];
	}

	private static string NewTempFilePath()
	{
		return Path.Combine(Path.GetTempPath(), $"{TempFilePrefix}.{Guid.NewGuid():N}.csv");
	}

	private static void DeleteIfExists(string path)
	{
		if (File.Exists(path))
		{
			File.Delete(path);
		}
	}

	private static async Task<CoordinatorFixture> BuildCoordinatorAsync()
	{
		var configDir = TestConfigLocator.GetConfigDirectory("WithGroups");
		var configLoadResult = await ConfigFacade.LoadAndValidateAsync(configDir);
		var configuration = configLoadResult.EnsureSuccess("Test config load");

		var services = new ServiceCollection()
			.AddLogging()
			.AddSingleton(configuration)
			.AddRecipe()
			.AddClipboard()
			.AddCsv()
			.AddSingleton<StubS7Service>()
			.AddSingleton<IS7Connection>(sp => sp.GetRequiredService<StubS7Service>())
			.AddSingleton<IS7Reader>(sp => sp.GetRequiredService<StubS7Service>())
			.AddSingleton<IS7ExecutionStream>(sp => sp.GetRequiredService<StubS7Service>())
			.AddSingleton<StubPlcSyncService>()
			.AddSingleton<IPlcSyncService>(sp => sp.GetRequiredService<StubPlcSyncService>())
			.AddSingleton<IPlcSyncOwnership, StubPlcSyncOwnership>()
			.BuildServiceProvider();

		var session = services.GetRequiredService<RecipeSession>();
		var plc = services.GetRequiredService<PlcLifecycleManager>();
		plc.Initialize();
		session.Reset().EnsureSuccess("Session reset");

		var recipeMetadataRegistry = services.GetRequiredService<RecipeMetadataRegistry>();
		var panel = new MessagePanelViewModel();
		var appConfiguration = services.GetRequiredService<AppConfiguration>();
		var csvService = services.GetRequiredService<CsvService>();
		var coordinator = new RecipeCoordinator(
			session,
			plc,
			csvService,
			appConfiguration,
			recipeMetadataRegistry,
			new AppFlows(),
			panel,
			NullLogger<RecipeCoordinator>.Instance);
		coordinator.Initialize();

		return new CoordinatorFixture(
			coordinator,
			panel,
			session,
			services.GetRequiredService<StubPlcSyncService>(),
			services);
	}

	private sealed record CoordinatorFixture(
		RecipeCoordinator Coordinator,
		MessagePanelViewModel Panel,
		RecipeSession Session,
		StubPlcSyncService SyncService,
		ServiceProvider Services) : IDisposable
	{
		public void Dispose()
		{
			Coordinator.Dispose();
			Panel.Dispose();
			Services.Dispose();
		}
	}
}
