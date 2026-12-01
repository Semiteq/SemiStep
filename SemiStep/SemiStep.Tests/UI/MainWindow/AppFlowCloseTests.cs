using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;

using Avalonia.Headless.XUnit;
using Avalonia.Threading;

using AwesomeAssertions;

using Microsoft.Extensions.Logging.Abstractions;

using SemiStep.Core.Plc.State;
using SemiStep.Core.Recipes.Import;
using SemiStep.Tests.Core.Helpers;
using SemiStep.Tests.Helpers;
using SemiStep.Tests.UI.Helpers;

using SemiStep.UI.MainWindow;
using SemiStep.UI.Plc;
using SemiStep.UI.RecipeFile;
using SemiStep.UI.ShutdownService;

using Xunit;

using MainWindowView = SemiStep.UI.MainWindow.MainWindow;

namespace SemiStep.Tests.UI.MainWindow;

/// <summary>
/// A close request in a flow phase with nothing in front is kept and runs the exit checks at the flow end.
/// </summary>
[Trait("Component", "UI")]
[Trait("Area", "AppFlow")]
[Trait("Category", "Integration")]
public sealed class AppFlowCloseTests : IAsyncLifetime
{
	private readonly UIFixture _fixture;
	private readonly string _filePath = Path.Combine(Path.GetTempPath(), $"app-flow-close-{Guid.NewGuid():N}.csv");
	private HeldCsvService _heldCsvService = null!;
	private CsvFileSerializer _serializer = null!;
	private MainWindowViewModel _viewModel = null!;
	private MainWindowView _window = null!;
	private int _conflictsRaised;

	public AppFlowCloseTests()
	{
		_fixture = new UIFixture(serializer =>
		{
			_serializer = serializer;
			return _heldCsvService = new HeldCsvService(serializer);
		});
	}

	public async ValueTask InitializeAsync()
	{
		await _fixture.InitializeAsync();
		_fixture.SeedRecipe(2);
		_viewModel = _fixture.CreateMainWindowViewModel();
		_fixture.Plc.PlcRecipeConflictDetected += _ => Interlocked.Increment(ref _conflictsRaised);
		_viewModel.RecipeGrid.Initialize();
		_window = new MainWindowView { ViewModel = _viewModel };
		_window.Show();
		Dispatcher.UIThread.RunJobs();
		_viewModel.RecipeFile.SaveFileInteraction.RegisterHandler(context => context.SetOutput(_filePath));
	}

	public async ValueTask DisposeAsync()
	{
		_heldCsvService.Release();
		foreach (var dialog in _window.OwnedWindows.ToList())
		{
			dialog.Close();
		}

		Dispatcher.UIThread.RunJobs();
		_fixture.Session.MarkSaved();
		_window.Close();
		_viewModel.Dispose();
		await _fixture.DisposeAsync();
		File.Delete(_filePath);
	}

	[AvaloniaFact]
	public async Task CloseRequestDuringASaveWrite_IsKept_AndClosesWhenTheSaveLeavesTheRecipeClean()
	{
		var save = _viewModel.RecipeFile.SaveRecipeCommand.Execute().ToTask();
		await _heldCsvService.SaveEntered;

		_window.Close();
		Dispatcher.UIThread.RunJobs();

		_window.IsVisible.Should().BeTrue();
		_window.OwnedWindows.Should().BeEmpty("nothing is stacked over the file write");

		_heldCsvService.Release();
		(await save).Should().BeTrue();
		await WaitUntilAsync(() => !_window.IsVisible);
	}

	[AvaloniaFact]
	public async Task KeptCloseRunsBeforeAWaitingConflict_AndTheConflictComparesAgainAfterTheExitFlow()
	{
		var save = _viewModel.RecipeFile.SaveRecipeCommand.Execute().ToTask();
		await _heldCsvService.SaveEntered;
		await RaiseConflictAsync();
		_window.Close();
		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId).IsSuccess.Should().BeTrue();

		_heldCsvService.Release();
		(await save).Should().BeTrue();
		await WaitUntilAsync(() => _window.OwnedWindows.OfType<ExitConfirmationDialog>().Any());

		_window.OwnedWindows.OfType<PlcConflictDialog>().Should().BeEmpty();
		_fixture.S7Service.ReadRecipeFromPlcCallCount.Should().Be(1, "the exit flow keeps the conflict waiting");

		_window.OwnedWindows.OfType<ExitConfirmationDialog>().Single().Close(UnsavedChangesChoice.Cancel);
		await WaitUntilAsync(() => _window.OwnedWindows.OfType<PlcConflictDialog>().Any());

		_window.IsVisible.Should().BeTrue();
		_fixture.S7Service.ReadRecipeFromPlcCallCount.Should().Be(2);
	}

	[AvaloniaFact]
	public async Task ExitThatClosesTheWindow_RunsNoComparisonForAWaitingConflict()
	{
		_window.Close();
		var prompt = _window.OwnedWindows.OfType<ExitConfirmationDialog>().Should().ContainSingle().Subject;
		await RaiseConflictAsync();

		prompt.Close(UnsavedChangesChoice.DontSave);
		await WaitUntilAsync(() => !_window.IsVisible);
		await SettleAsync();

		_fixture.S7Service.ReadRecipeFromPlcCallCount.Should().Be(1, "the window is gone, so nothing compares again");
	}

	[AvaloniaFact]
	public async Task CloseKeptDuringASaveWrite_IsDropped_WhenTheFlowShowsAPicker()
	{
		var recipe = RecipeStubs.WithSteps(RecipeTestDriver.WaitActionId, 2);
		(await new CsvService(_serializer, NullLogger<CsvService>.Instance).SaveAsync(recipe, _filePath)).IsSuccess
			.Should().BeTrue();
		var pickedPaths = new Queue<string?>([_filePath, null]);
		_viewModel.RecipeFile.OpenFileInteraction.RegisterHandler(context => context.SetOutput(pickedPaths.Dequeue()));
		_viewModel.RecipeFile.UnsavedChangesInteraction.RegisterHandler(
			context => context.SetOutput(UnsavedChangesChoice.Save));
		_fixture.Session.MarkSaved();
		await _viewModel.RecipeFile.LoadRecipeCommand.Execute();
		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId).IsSuccess.Should().BeTrue();

		var open = _viewModel.RecipeFile.LoadRecipeCommand.Execute().ToTask();
		await _heldCsvService.SaveEntered;
		_window.Close();
		Dispatcher.UIThread.RunJobs();
		_heldCsvService.Release();
		await open;
		await SettleAsync();

		pickedPaths.Should().BeEmpty("the picker opened after the save");
		_window.IsVisible.Should().BeTrue("the picker supersedes a close request kept before it");
	}

	private static async Task SettleAsync()
	{
		for (var i = 0; i < 10; i++)
		{
			Dispatcher.UIThread.RunJobs();
			await Task.Delay(10, TestContext.Current.CancellationToken);
		}
	}

	private async Task RaiseConflictAsync()
	{
		var plcRecipe = RecipeStubs.WithSteps(RecipeTestDriver.WaitActionId, 3);
		_fixture.S7Service.ManagingAreaToReturn =
			new PlcManagingAreaState(Committed: true, RecipeLines: plcRecipe.StepCount);
		_fixture.S7Service.RecipeToReturn = plcRecipe;
		(await _fixture.PlcUiAdapter.EnableSync()).IsSuccess.Should().BeTrue();
		_fixture.S7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await WaitUntilAsync(() => _conflictsRaised == 1);
	}

	private static async Task WaitUntilAsync(Func<bool> predicate)
	{
		await TestHelpers.WaitUntilAsync(
			() =>
			{
				Dispatcher.UIThread.RunJobs();
				return predicate();
			},
			TestContext.Current.CancellationToken);
	}
}
