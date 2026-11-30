using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Windows.Input;

using Avalonia.Headless.XUnit;
using Avalonia.Threading;

using AwesomeAssertions;

using SemiStep.Tests.Core.Helpers;
using SemiStep.Tests.Helpers;
using SemiStep.Tests.UI.Helpers;

using SemiStep.UI.MainWindow;
using SemiStep.UI.RecipeFile;

using Xunit;

using MainWindowView = SemiStep.UI.MainWindow.MainWindow;

namespace SemiStep.Tests.UI.RecipeFile;

[Trait("Component", "UI")]
[Trait("Area", "RecipeFile")]
[Trait("Category", "Integration")]
public sealed class RecipeFileSaveInFlightTests : IAsyncLifetime
{
	private const int DirtyStepCount = 2;

	private readonly UIFixture _fixture;
	private readonly string _savePath =
		Path.Combine(Path.GetTempPath(), $"SemiStep.SaveInFlight.{Guid.NewGuid():N}.csv");
	private HeldCsvService _heldCsvService = null!;
	private MainWindowViewModel _viewModel = null!;
	private MainWindowView _window = null!;

	public RecipeFileSaveInFlightTests()
	{
		_fixture = new UIFixture(serializer => _heldCsvService = new HeldCsvService(serializer));
	}

	private RecipeFileViewModel RecipeFile => _viewModel.RecipeFile;

	public async ValueTask InitializeAsync()
	{
		await _fixture.InitializeAsync();
		_fixture.SeedRecipe(DirtyStepCount);
		_viewModel = _fixture.CreateMainWindowViewModel();
		_window = new MainWindowView { ViewModel = _viewModel };
		_window.Show();
		// The window registers its own handlers first, so the test handlers below win (LIFO).
		Dispatcher.UIThread.RunJobs();
		RecipeFile.SaveFileInteraction.RegisterHandler(context => context.SetOutput(_savePath));
		RecipeFile.UnsavedChangesInteraction.RegisterHandler(context => context.SetOutput(UnsavedChangesChoice.Save));
	}

	public async ValueTask DisposeAsync()
	{
		_heldCsvService.Release();
		_fixture.Session.MarkSaved();
		_window.Close();
		_viewModel.Dispose();
		await _fixture.DisposeAsync();
		File.Delete(_savePath);
	}

	[AvaloniaFact]
	public async Task ExitSave_EditDuringWrite_KeepsWindowOpen()
	{
		var exit = _window.HandleExitChoiceAsync(UnsavedChangesChoice.Save);
		await _heldCsvService.SaveEntered;

		EditRecipe();
		_heldCsvService.Release();
		await exit;

		_window.IsVisible.Should().BeTrue("the edit made during the write is not in the file");
		_fixture.Coordinator.IsDirty.Should().BeTrue();
	}

	[AvaloniaFact]
	public async Task NewSave_EditDuringWrite_KeepsTheEditedRecipe()
	{
		var newRecipe = RecipeFile.NewRecipeCommand.Execute().ToTask();
		await _heldCsvService.SaveEntered;

		EditRecipe();
		var editedRecipe = _fixture.Coordinator.CurrentRecipe;
		_heldCsvService.Release();
		await newRecipe;

		_fixture.Coordinator.CurrentRecipe.Should().BeSameAs(
			editedRecipe, "the edit made during the write is not in the file");
		_fixture.Coordinator.IsDirty.Should().BeTrue();
	}

	[AvaloniaTheory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task SaveInFlight_DisablesNewAndOpen_UntilTheSaveEnds(bool saveAs)
	{
		var command = saveAs ? RecipeFile.SaveAsRecipeCommand : RecipeFile.SaveRecipeCommand;
		var save = command.Execute(Unit.Default).ToTask();
		await _heldCsvService.SaveEntered;
		Dispatcher.UIThread.RunJobs();

		CanExecute(RecipeFile.NewRecipeCommand).Should().BeFalse("a late save would repoint the file name");
		CanExecute(RecipeFile.LoadRecipeCommand).Should().BeFalse("a late save would repoint the file name");

		_heldCsvService.Release();
		(await save).Should().BeTrue();
		Dispatcher.UIThread.RunJobs();

		CanExecute(RecipeFile.NewRecipeCommand).Should().BeTrue();
		CanExecute(RecipeFile.LoadRecipeCommand).Should().BeTrue();
	}

	private static bool CanExecute(ICommand command)
	{
		return command.CanExecute(null);
	}

	private void EditRecipe()
	{
		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId).IsSuccess.Should().BeTrue();
	}
}
