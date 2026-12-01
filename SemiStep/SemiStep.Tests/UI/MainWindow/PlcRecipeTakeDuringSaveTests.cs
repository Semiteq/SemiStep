using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;

using Avalonia.Headless.XUnit;
using Avalonia.Threading;

using AwesomeAssertions;

using SemiStep.Core.Plc.State;
using SemiStep.Tests.Core.Helpers;
using SemiStep.Tests.Helpers;
using SemiStep.Tests.UI.Helpers;

using SemiStep.UI.Localization;
using SemiStep.UI.MainWindow;
using SemiStep.UI.Plc;
using SemiStep.UI.RecipeFile;

using Xunit;

namespace SemiStep.Tests.UI.MainWindow;

/// <summary>A conflict waits for a save to end, so the saved file name never lands on the taken recipe.</summary>
[Trait("Component", "UI")]
[Trait("Area", "PlcConflict")]
[Trait("Category", "Integration")]
public sealed class PlcRecipeTakeDuringSaveTests : IAsyncLifetime
{
	private readonly UIFixture _fixture;
	private readonly string _savedAsFilePath =
		Path.Combine(Path.GetTempPath(), $"take-during-save-{Guid.NewGuid():N}.csv");
	private HeldCsvService _heldCsvService = null!;
	private MainWindowViewModel _viewModel = null!;

	public PlcRecipeTakeDuringSaveTests()
	{
		_fixture = new UIFixture(serializer => _heldCsvService = new HeldCsvService(serializer));
	}

	public async ValueTask InitializeAsync()
	{
		await _fixture.InitializeAsync();
		_fixture.SeedRecipe(2);
		_viewModel = _fixture.CreateMainWindowViewModel();
	}

	public async ValueTask DisposeAsync()
	{
		_viewModel.Dispose();
		await _fixture.DisposeAsync();
		File.Delete(_savedAsFilePath);
	}

	[AvaloniaFact]
	public async Task ConflictDuringASave_WaitsForTheSave_ThenTheTakeLeavesTheRecipeUntitled()
	{
		_viewModel.RecipeFile.SaveFileInteraction.RegisterHandler(context => context.SetOutput(_savedAsFilePath));
		_viewModel.RecipeFile.UnsavedChangesInteraction.RegisterHandler(
			context => context.SetOutput(UnsavedChangesChoice.DontSave));
		var conflictDialogCount = 0;
		_viewModel.ConflictFlow.ResolveConflictInteraction.RegisterHandler(context =>
		{
			conflictDialogCount++;
			context.SetOutput(PlcConflictChoice.LoadFromPlc);
		});
		var save = _viewModel.RecipeFile.SaveAsRecipeCommand.Execute().ToTask();
		await _heldCsvService.SaveEntered;

		var plcRecipe = RecipeStubs.WithSteps(RecipeTestDriver.WaitActionId, 3);
		_fixture.S7Service.ManagingAreaToReturn =
			new PlcManagingAreaState(Committed: true, RecipeLines: plcRecipe.StepCount);
		_fixture.S7Service.RecipeToReturn = plcRecipe;
		(await _fixture.PlcUiAdapter.EnableSync()).IsSuccess.Should().BeTrue();
		_fixture.S7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await WaitUntilAsync(() => _fixture.PlcUiAdapter.IsPlcConflictOpen);
		Dispatcher.UIThread.RunJobs();
		conflictDialogCount.Should().Be(0, "the conflict waits for the save");

		_heldCsvService.Release();
		(await save).Should().BeTrue();
		await WaitUntilAsync(() => _fixture.PlcSyncService.WritePauseEnds.Count > 0 && !_viewModel.IsBusy);

		conflictDialogCount.Should().Be(1);
		_fixture.Coordinator.CurrentRecipe.StepCount.Should().Be(plcRecipe.StepCount);
		_viewModel.RecipeFile.CurrentFilePath.Should().BeNull();
		_viewModel.WindowTitle.Should().Be("SemiStep - " + Resources.WindowTitlePlcRecipe + " *");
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
