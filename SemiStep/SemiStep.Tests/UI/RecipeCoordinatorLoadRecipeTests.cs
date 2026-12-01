using System.Collections.Immutable;

using Avalonia.Headless.XUnit;
using Avalonia.Threading;

using AwesomeAssertions;

using FluentResults;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using SemiStep.Core.Configuration;
using SemiStep.Core.Configuration.Facade;
using SemiStep.Core.Plc;
using SemiStep.Core.Plc.Sync.Ownership;
using SemiStep.Core.Recipes;
using SemiStep.Core.Recipes.Clipboard;
using SemiStep.Core.Recipes.Import;
using SemiStep.Core.Shared;
using SemiStep.Tests.Core.Helpers;
using SemiStep.Tests.Helpers;
using SemiStep.Tests.UI.Helpers;

using SemiStep.UI.Coordinator;
using SemiStep.UI.MessageService;

using Xunit;

namespace SemiStep.Tests.UI;

[Trait("Component", "UI")]
[Trait("Area", "Coordinator")]
[Trait("Category", "Integration")]
public sealed class RecipeCoordinatorLoadRecipeTests
{
	private const string TempFilePrefix = "SemiStep.CoordinatorTest";

	[AvaloniaFact]
	public async Task LoadRecipeAsync_Success_ClearsMessagePanelBeforeAddingNewReasons()
	{
		var (coordinator, panel) = await BuildCoordinatorAsync(services => services.AddCsv());
		coordinator.AppendStep(RecipeTestDriver.WaitActionId);
		var tempFilePath = Path.Combine(Path.GetTempPath(), $"{TempFilePrefix}.{Guid.NewGuid():N}.csv");
		await coordinator.SaveRecipeAsync(tempFilePath);

		try
		{
			// Establish a dirty panel precondition via a genuine structural warning: an
			// unclosed For loop is a real snapshot reason, so the snapshot-fed panel becomes non-empty.
			coordinator.AppendStep(RecipeTestDriver.ForLoopActionId);
			panel.Entries.Should().Contain(
				entry => entry.IsWarning,
				"an unclosed For loop is a genuine structural defect that lands in the snapshot");

			await coordinator.LoadRecipeAsync(tempFilePath);

			panel.Entries.Should().BeEmpty(
				"a successful load rebuilds the panel from the loaded recipe's snapshot, clearing the prior warning");
		}
		finally
		{
			coordinator.Dispose();
			panel.Dispose();
			File.Delete(tempFilePath);
		}
	}

	[AvaloniaFact]
	public async Task LoadRecipeAsync_Failure_DoesNotPopulateValidationPanel()
	{
		var (coordinator, panel) = await BuildCoordinatorAsync(services => services.AddCsv());

		try
		{
			panel.Entries.Should().BeEmpty("the panel starts clean before any load");

			var result = await coordinator.LoadRecipeAsync("nonexistent/path/recipe.csv");

			result.IsFailed.Should().BeTrue("loading a nonexistent file must fail");
			result.Errors.Should().NotBeEmpty(
				"a failed load is an operation outcome and must carry its error on the returned Result");

			panel.HasErrors.Should().BeFalse(
				"a failed load is an operation outcome, not a structural defect, so it leaves the snapshot-fed panel untouched");
			panel.ErrorCount.Should().Be(0);
			panel.Entries.Should().BeEmpty(
				"the panel reflects the unchanged recipe snapshot; the failure is surfaced transiently by the initiating VM");
		}
		finally
		{
			coordinator.Dispose();
			panel.Dispose();
		}
	}

	[AvaloniaFact]
	public async Task LoadRecipeAsync_AnalyzerFailure_DoesNotPopulateValidationPanel()
	{
		var (coordinator, panel, services) = await BuildCoordinatorWithServicesAsync(services => services.AddCsv());

		var csvService = services.GetRequiredService<CsvService>();
		var tempFilePath = Path.Combine(Path.GetTempPath(), $"{TempFilePrefix}.{Guid.NewGuid():N}.csv");

		try
		{
			// A recipe whose loop nesting exceeds RecipeAnalyzer.MaxLoopDepth (3) passes
			// ImportedRecipeValidator (which only checks per-step property validity, not loop
			// structure) but FAILS RecipeAnalyzer.Analyze. Such a load leaves the session
			// unchanged, and its IError reasons must NOT leak into the validation panel.
			var deeplyNestedRecipe = BuildRecipeWithLoopNesting(4);
			(await csvService.SaveAsync(deeplyNestedRecipe, tempFilePath))
				.EnsureSuccess("Writing the deeply-nested CSV fixture");

			panel.Entries.Should().BeEmpty("the panel starts clean before any load");

			var result = await coordinator.LoadRecipeAsync(tempFilePath);

			result.IsFailed.Should().BeTrue(
				"a recipe whose loop nesting exceeds the analyzer limit must fail to load");
			result.Errors.Should().NotBeEmpty(
				"the analyzer failure is an operation outcome carried on the returned Result");

			panel.HasErrors.Should().BeFalse(
				"an analyzer failure on load is an operation outcome, not the current recipe's structural state, "
				+ "so it must not leak into the snapshot-fed validation panel");
			panel.ErrorCount.Should().Be(0);
			panel.Entries.Should().BeEmpty(
				"the validation panel surfaces reasons only from a successful snapshot");
		}
		finally
		{
			coordinator.Dispose();
			panel.Dispose();
			services.Dispose();
			File.Delete(tempFilePath);
		}
	}

	[AvaloniaFact]
	public async Task LoadRecipeAsync_Failure_DoesNotEmitSignal()
	{
		var (coordinator, panel) = await BuildCoordinatorAsync(services => services.AddCsv());

		try
		{
			var sink = new RecordingRecipeSink();
			coordinator.Mutated += sink.OnMutation;

			await coordinator.LoadRecipeAsync("nonexistent/path/recipe.csv");

			sink.Signals.Should().BeEmpty();
		}
		finally
		{
			coordinator.Dispose();
			panel.Dispose();
		}
	}

	[AvaloniaFact]
	public async Task LoadRecipeAsync_EmptyRecipe_PanelHasNoWarnings()
	{
		var (coordinator, panel) = await BuildCoordinatorAsync(services => services.AddCsv());
		var tempFilePath = Path.Combine(Path.GetTempPath(), $"{TempFilePrefix}.{Guid.NewGuid():N}.csv");

		try
		{
			await coordinator.SaveRecipeAsync(tempFilePath);

			var result = await coordinator.LoadRecipeAsync(tempFilePath);

			result.IsSuccess.Should().BeTrue("loading a valid empty CSV must succeed");
			panel.Entries.Should().NotContain(e => e.IsWarning,
				"an empty recipe is a normal initial state and must not produce warnings");
		}
		finally
		{
			coordinator.Dispose();
			panel.Dispose();
			File.Delete(tempFilePath);
		}
	}

	[AvaloniaFact]
	public async Task LoadRecipeAsync_RowCountMismatch_CarriesWarningOnSuccessResult()
	{
		var (coordinator, panel) = await BuildCoordinatorAsync(services => services.AddCsv());
		coordinator.AppendStep(RecipeTestDriver.WaitActionId);
		var tempFilePath = Path.Combine(Path.GetTempPath(), $"{TempFilePrefix}.{Guid.NewGuid():N}.csv");
		await coordinator.SaveRecipeAsync(tempFilePath);

		try
		{
			// SaveAsync always writes a correct ROWS header, so a round-trip cannot trigger the
			// mismatch; patch the metadata to a wrong value to simulate a hand-edited recipe.
			var original = await File.ReadAllTextAsync(tempFilePath);
			var patched = original.Replace("# ROWS=\"1\"", "# ROWS=\"99\"", StringComparison.Ordinal);
			patched.Should().NotBe(original, "the ROWS header must actually change for the fixture to be valid");
			await File.WriteAllTextAsync(tempFilePath, patched);

			var result = await coordinator.LoadRecipeAsync(tempFilePath);

			result.IsSuccess.Should().BeTrue("a row-count mismatch is a warning, not a load failure");
			result.Successes.OfType<Warning>()
				.Should().ContainSingle("the CSV load-integrity warning must ride the returned success Result")
				.Which.Message.Should().Contain("Row count mismatch");
		}
		finally
		{
			coordinator.Dispose();
			panel.Dispose();
			File.Delete(tempFilePath);
		}
	}

	[AvaloniaFact]
	public async Task SaveRecipeAsync_Failure_ReturnsFailed()
	{
		var (coordinator, panel) = await BuildCoordinatorAsync(services =>
		{
			services.AddCsv();
			services.AddSingleton<CsvService>(sp => new ThrowingCsvService(
				sp.GetRequiredService<CsvFileSerializer>()));
		});

		try
		{
			var result = await coordinator.SaveRecipeAsync("any/path.csv");

			result.IsFailed.Should().BeTrue();
		}
		finally
		{
			coordinator.Dispose();
			panel.Dispose();
		}
	}

	[AvaloniaFact]
	public async Task SaveRecipeAsync_EditWhileWriting_KeepsTheEditUnsaved()
	{
		HeldCsvService? heldCsvService = null;
		var (coordinator, panel) = await BuildCoordinatorAsync(services =>
		{
			services.AddCsv();
			services.AddSingleton<CsvService>(sp =>
				heldCsvService = new HeldCsvService(sp.GetRequiredService<CsvFileSerializer>()));
		});
		var tempFilePath = Path.Combine(Path.GetTempPath(), $"{TempFilePrefix}.{Guid.NewGuid():N}.csv");
		coordinator.AppendStep(RecipeTestDriver.WaitActionId);

		try
		{
			var saveTask = coordinator.SaveRecipeAsync(tempFilePath);
			await heldCsvService!.SaveEntered;

			coordinator.AppendStep(RecipeTestDriver.WaitActionId).IsSuccess.Should().BeTrue();
			heldCsvService.Release();
			(await saveTask).IsSuccess.Should().BeTrue();

			coordinator.IsDirty.Should().BeTrue("the edit made during the write is not in the file");
			coordinator.Undo().IsSuccess.Should().BeTrue();
			coordinator.IsDirty.Should().BeFalse("undo returned to the state the save wrote");
		}
		finally
		{
			heldCsvService?.Release();
			coordinator.Dispose();
			panel.Dispose();
			File.Delete(tempFilePath);
		}
	}

	[AvaloniaFact]
	public async Task SaveRecipeAsync_IoException_ConvertsToFailedResult()
	{
		var (coordinator, panel) = await BuildCoordinatorAsync(services => services.AddCsv());

		// Use an existing file as the directory portion of the target path.
		// File.Move into a "directory" that is actually a file throws an IOException
		// from inside CsvFileIo.WriteRecipeFileAsync — exercises the catch block in CsvService.SaveAsync.
		var blockingFile = Path.Combine(Path.GetTempPath(), $"{TempFilePrefix}.{Guid.NewGuid():N}.blocker");
		await File.WriteAllTextAsync(blockingFile, "blocker");
		var unwritablePath = Path.Combine(blockingFile, "child.csv");

		try
		{
			var result = await coordinator.SaveRecipeAsync(unwritablePath);

			result.IsFailed.Should().BeTrue(
				"a real IOException from the underlying file system must be converted to "
				+ "Result.Fail by CsvService.SaveAsync");
		}
		finally
		{
			coordinator.Dispose();
			panel.Dispose();
			File.Delete(blockingFile);
		}
	}

	[AvaloniaFact]
	public async Task LoadAndSave_WhenTheFileWorkEndsOnAPoolThread_RunOnTheUiThread()
	{
		PoolThreadCsvService? csvService = null;
		var logger = new ContextRecordingLogger();
		var (coordinator, panel) = await BuildCoordinatorAsync(
			services =>
			{
				services.AddCsv();
				services.AddSingleton<CsvService>(sp =>
					csvService = new PoolThreadCsvService(sp.GetRequiredService<CsvFileSerializer>()));
			},
			logger);
		var tempFilePath = Path.Combine(Path.GetTempPath(), $"{TempFilePrefix}.{Guid.NewGuid():N}.csv");
		coordinator.AppendStep(RecipeTestDriver.WaitActionId);

		try
		{
			(await coordinator.SaveRecipeAsync(tempFilePath)).IsSuccess.Should().BeTrue();
			(await coordinator.LoadRecipeAsync(tempFilePath)).IsSuccess.Should().BeTrue();

			csvService!.CallsEndedOffTheUiThread.Should().Be(2, "precondition: both file calls end on a pool thread");
			coordinator.IsDirty.Should().BeFalse();
			logger.EntriesOnUiThread.Should().NotBeEmpty()
				.And.OnlyContain(onUiThread => onUiThread, "the session changes on the thread the coordinator logs from");
		}
		finally
		{
			coordinator.Dispose();
			panel.Dispose();
			File.Delete(tempFilePath);
		}
	}

	private static async Task<(RecipeCoordinator Coordinator, MessagePanelViewModel Panel)>
		BuildCoordinatorAsync(Action<IServiceCollection> registerCsvService, ILogger<RecipeCoordinator>? logger = null)
	{
		var (coordinator, panel, _) = await BuildCoordinatorWithServicesAsync(registerCsvService, logger);
		return (coordinator, panel);
	}

	private static async Task<(RecipeCoordinator Coordinator, MessagePanelViewModel Panel, ServiceProvider Services)>
		BuildCoordinatorWithServicesAsync(
			Action<IServiceCollection> registerCsvService,
			ILogger<RecipeCoordinator>? logger = null)
	{
		var configDir = TestConfigLocator.GetConfigDirectory("WithGroups");
		var configLoadResult = await ConfigFacade.LoadAndValidateAsync(configDir);
		var configuration = configLoadResult.EnsureSuccess("Test config load");

		var serviceCollection = new ServiceCollection()
			.AddLogging()
			.AddSingleton(configuration)
			.AddRecipe()
			.AddClipboard()
			.AddSingleton<StubS7Service>()
			.AddSingleton<IS7Connection>(sp => sp.GetRequiredService<StubS7Service>())
			.AddSingleton<IS7Reader>(sp => sp.GetRequiredService<StubS7Service>())
			.AddSingleton<IS7ExecutionStream>(sp => sp.GetRequiredService<StubS7Service>())
			.AddSingleton<IPlcSyncService, StubPlcSyncService>()
			.AddSingleton<IPlcSyncOwnership, StubPlcSyncOwnership>();

		registerCsvService(serviceCollection);

		var services = serviceCollection.BuildServiceProvider();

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
			logger ?? NullLogger<RecipeCoordinator>.Instance);
		coordinator.Initialize();

		return (coordinator, panel, services);
	}

	private static Recipe BuildRecipeWithLoopNesting(int depth)
	{
		var forStep = new Step(
			RecipeTestDriver.ForLoopActionId,
			new Dictionary<PropertyId, PropertyValue>
			{
				[new PropertyId(RecipeTestDriver.TaskColumn)] = PropertyValue.FromFloat(1f)
			}.ToImmutableDictionary());
		var endForStep = new Step(
			RecipeTestDriver.EndForLoopActionId,
			[]);

		var steps = ImmutableList<Step>.Empty;
		for (var i = 0; i < depth; i++)
		{
			steps = steps.Add(forStep);
		}

		for (var i = 0; i < depth; i++)
		{
			steps = steps.Add(endForStep);
		}

		return new Recipe(steps);
	}

	/// <summary>Ends each file call on a pool thread with no synchronization context.</summary>
	private sealed class PoolThreadCsvService(CsvFileSerializer csvFileSerializer)
		: CsvService(csvFileSerializer, NullLogger<CsvService>.Instance)
	{
		public int CallsEndedOffTheUiThread { get; private set; }

		public override async Task<Result<Recipe>> LoadAsync(string filePath)
		{
			await Task.Delay(1).ConfigureAwait(false);
			var result = await base.LoadAsync(filePath);
			CountIfOffTheUiThread();
			return result;
		}

		public override async Task<Result> SaveAsync(Recipe recipe, string filePath)
		{
			await Task.Delay(1).ConfigureAwait(false);
			var result = await base.SaveAsync(recipe, filePath);
			CountIfOffTheUiThread();
			return result;
		}

		private void CountIfOffTheUiThread()
		{
			if (SynchronizationContext.Current is not AvaloniaSynchronizationContext)
			{
				CallsEndedOffTheUiThread++;
			}
		}
	}

	/// <summary>Records, per log call, whether it ran on the UI thread.</summary>
	private sealed class ContextRecordingLogger : ILogger<RecipeCoordinator>
	{
		public List<bool> EntriesOnUiThread { get; } = [];

		public IDisposable? BeginScope<TState>(TState state) where TState : notnull
		{
			return null;
		}

		public bool IsEnabled(LogLevel logLevel)
		{
			return true;
		}

		public void Log<TState>(
			LogLevel logLevel,
			EventId eventId,
			TState state,
			Exception? exception,
			Func<TState, Exception?, string> formatter)
		{
			EntriesOnUiThread.Add(SynchronizationContext.Current is AvaloniaSynchronizationContext);
		}
	}
}
