using System.Reactive.Concurrency;

using Avalonia.Headless.XUnit;
using Avalonia.Threading;

using AwesomeAssertions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using SemiStep.Core.Configuration;
using SemiStep.Core.Plc.State;
using SemiStep.Core.Recipes;
using SemiStep.Tests.Core.Helpers;
using SemiStep.Tests.Helpers;
using SemiStep.Tests.UI.Helpers;

using SemiStep.UI.Coordinator;
using SemiStep.UI.Localization;
using SemiStep.UI.RecipeGrid;
using SemiStep.UI.RecipeGrid.Transposed;

using Xunit;

namespace SemiStep.Tests.UI.RecipeGrid;

// Pins the fail-loud creation contract: an unknown action key during projection throws instead
// of silently skipping the step (which would desync index-based dispatch). The surfaces are
// constructed directly with a registry lacking the seeded action key — the UIFixture factories
// share the fixture registry and cannot produce the mismatch. On the Initialize() path the
// throw escapes and crashes; on the mutation path the surface's OnMutation catches it, reports
// to the message panel, and lets the multicast Mutated invocation proceed, so a probe handler
// subscribed after the failing surface still receives the signal.
[Trait("Component", "UI")]
[Trait("Area", "RecipeGrid")]
[Trait("Category", "Integration")]
public sealed class RecipeGridSurfaceFailLoudTests : IAsyncLifetime
{
	private readonly UIFixture _fixture = new();

	public async ValueTask InitializeAsync()
	{
		await _fixture.InitializeAsync();
		_fixture.Coordinator.NewRecipe();
		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId);
	}

	public async ValueTask DisposeAsync()
	{
		await _fixture.DisposeAsync();
	}

	[AvaloniaFact]
	public void CanonicalInitialize_UnknownActionKey_ThrowsWithStepNumberAndKey()
	{
		var registry = BuildRegistryWithoutWaitAction();
		using var surface = new CanonicalRecipeGridSurface(
			_fixture.Coordinator,
			_fixture.RunStateHolder,
			_fixture.EditGate,
			registry,
			new ComboBoxItemsProvider(registry),
			_fixture.ColumnBuilder,
			_fixture.MessagePanel,
			_fixture.ChangeMarkHistory,
			ImmediateScheduler.Instance,
			NullLogger<CanonicalRecipeGridSurface>.Instance);

		var act = surface.Initialize;

		act.Should().Throw<InvalidOperationException>()
			.WithMessage($"*Step 1*unknown action key*{RecipeTestDriver.WaitActionId}*");
	}

	[AvaloniaFact]
	public void TransposedInitialize_UnknownActionKey_ThrowsWithStepNumberAndKey()
	{
		var registry = BuildRegistryWithoutWaitAction();
		using var surface = new TransposedRecipeGridSurface(
			_fixture.Coordinator,
			_fixture.RunStateHolder,
			_fixture.EditGate,
			registry,
			new ComboBoxItemsProvider(registry),
			_fixture.AppConfiguration.GridStyle,
			_fixture.MessagePanel,
			_fixture.ChangeMarkHistory,
			ImmediateScheduler.Instance,
			NullLogger<TransposedRecipeGridSurface>.Instance);

		var act = surface.Initialize;

		act.Should().Throw<InvalidOperationException>()
			.WithMessage($"*Step 1*unknown action key*{RecipeTestDriver.WaitActionId}*");
	}

	[AvaloniaFact]
	public void CanonicalMutation_UnknownActionKey_ReportsErrorAndKeepsOtherSubscribersAlive()
	{
		var registry = BuildRegistryWithoutWaitAction();
		using var surface = new CanonicalRecipeGridSurface(
			_fixture.Coordinator,
			_fixture.RunStateHolder,
			_fixture.EditGate,
			registry,
			new ComboBoxItemsProvider(registry),
			_fixture.ColumnBuilder,
			_fixture.MessagePanel,
			_fixture.ChangeMarkHistory,
			ImmediateScheduler.Instance,
			NullLogger<CanonicalRecipeGridSurface>.Instance);
		ActivateWithOneKnownStep(surface);
		var probeSignals = new List<MutationSignal>();
		_fixture.Coordinator.Mutated += probeSignals.Add;

		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId);

		probeSignals.Should().ContainSingle(signal => signal is MutationSignal.StepAppended,
			"a projection failure in one surface must not starve later-subscribed Mutated handlers");
		surface.RecipeRows.Should().ContainSingle("the failed projection is left as-is");
		var errorEntry = _fixture.MessagePanel.Entries.Should()
			.ContainSingle(entry => entry.IsError).Subject;
		errorEntry.Message.Should().Match($"*Step 2*unknown action key*{RecipeTestDriver.WaitActionId}*");
	}

	[AvaloniaFact]
	public void TransposedMutation_UnknownActionKey_ReportsErrorAndKeepsOtherSubscribersAlive()
	{
		var registry = BuildRegistryWithoutWaitAction();
		using var surface = new TransposedRecipeGridSurface(
			_fixture.Coordinator,
			_fixture.RunStateHolder,
			_fixture.EditGate,
			registry,
			new ComboBoxItemsProvider(registry),
			_fixture.AppConfiguration.GridStyle,
			_fixture.MessagePanel,
			_fixture.ChangeMarkHistory,
			ImmediateScheduler.Instance,
			NullLogger<TransposedRecipeGridSurface>.Instance);
		ActivateWithOneKnownStep(surface);
		var probeSignals = new List<MutationSignal>();
		_fixture.Coordinator.Mutated += probeSignals.Add;

		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId);

		probeSignals.Should().ContainSingle(signal => signal is MutationSignal.StepAppended,
			"a projection failure in one surface must not starve later-subscribed Mutated handlers");
		surface.StepColumns.Should().ContainSingle("the failed projection is left as-is");
		var errorEntry = _fixture.MessagePanel.Entries.Should()
			.ContainSingle(entry => entry.IsError).Subject;
		errorEntry.Message.Should().Match($"*Step 2*unknown action key*{RecipeTestDriver.WaitActionId}*");
	}

	[AvaloniaFact]
	public void Mutation_UnknownActionKey_ReportsUnderTheTableContextAndLogsTheException()
	{
		var registry = BuildRegistryWithoutWaitAction();
		var logger = new RecordingLogger<CanonicalRecipeGridSurface>();
		using var surface = new CanonicalRecipeGridSurface(
			_fixture.Coordinator,
			_fixture.RunStateHolder,
			_fixture.EditGate,
			registry,
			new ComboBoxItemsProvider(registry),
			_fixture.ColumnBuilder,
			_fixture.MessagePanel,
			_fixture.ChangeMarkHistory,
			ImmediateScheduler.Instance,
			logger);
		ActivateWithOneKnownStep(surface);

		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId);

		var errorEntry = _fixture.MessagePanel.Entries.Should().ContainSingle(entry => entry.IsError).Subject;
		errorEntry.Message.Should().StartWith(new LocalizedText(nameof(Resources.RecipeTableUpdateFailed)).Localized);
		var logged = logger.Snapshot().Should().ContainSingle(entry => entry.Level == LogLevel.Error).Subject;
		logged.Exception.Should().BeOfType<UnknownActionKeyException>();
		logged.Properties.Should().Contain("Kind", nameof(MutationSignal.StepAppended));
	}

	[AvaloniaFact]
	public void UndoToAStateLeftWithAShortProjection_RestoresNoMarks()
	{
		_fixture.Coordinator.NewRecipe();
		var registry = BuildRegistryWithoutWaitAction();
		using var surface = new CanonicalRecipeGridSurface(
			_fixture.Coordinator,
			_fixture.RunStateHolder,
			_fixture.EditGate,
			registry,
			new ComboBoxItemsProvider(registry),
			_fixture.ColumnBuilder,
			_fixture.MessagePanel,
			_fixture.ChangeMarkHistory,
			ImmediateScheduler.Instance,
			NullLogger<CanonicalRecipeGridSurface>.Instance);
		surface.Initialize();
		_fixture.Coordinator.AppendStep(RecipeTestDriver.ForLoopActionId);
		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId);
		_fixture.Coordinator.ChangeStepAction(1, RecipeTestDriver.ForLoopActionId).IsSuccess.Should().BeTrue();
		_fixture.Coordinator.ChangeStepAction(0, RecipeTestDriver.WithGroupActionId).IsSuccess.Should().BeTrue();
		surface.RecipeRows.Should().ContainSingle("precondition: the failed append left the projection short")
			.Which.ChangedColumns.Should().NotBeEmpty("precondition: the action change marks the row");
		_fixture.Coordinator.AppendStep(RecipeTestDriver.ForLoopActionId);

		_fixture.Coordinator.Undo().IsSuccess.Should().BeTrue();

		surface.RecipeRows.Should().HaveCount(2);
		surface.RecipeRows.Should().OnlyContain(row => row.ChangedColumns.Count == 0);
	}

	[AvaloniaFact]
	public async Task FailedRebuildDuringARun_PaintsTheRowsItBuilt()
	{
		_fixture.Coordinator.NewRecipe();
		for (var i = 0; i < 3; i++)
		{
			_fixture.Coordinator.AppendStep(RecipeTestDriver.WithGroupActionId);
		}

		var registry = BuildRegistryWithoutWaitAction();
		using var surface = new CanonicalRecipeGridSurface(
			_fixture.Coordinator,
			_fixture.RunStateHolder,
			_fixture.EditGate,
			registry,
			new ComboBoxItemsProvider(registry),
			_fixture.ColumnBuilder,
			_fixture.MessagePanel,
			_fixture.ChangeMarkHistory,
			ImmediateScheduler.Instance,
			NullLogger<CanonicalRecipeGridSurface>.Instance);
		surface.Initialize();
		_fixture.S7Service.PushExecutionState(PlcExecutionInfo.Empty with { RecipeActive = true, ActualLine = 1 });
		Dispatcher.UIThread.RunJobs();
		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId);

		await _fixture.ReloadFromCsvAsync();
		Dispatcher.UIThread.RunJobs();

		surface.RecipeRows.Should().HaveCount(3, "precondition: the rebuild stopped at the unknown action");
		surface.RecipeRows.Select(row => (row.IsPastStep, row.IsCurrentStep))
			.Should().Equal((true, false), (false, true), (false, false));
	}

	private RecipeMetadataRegistry BuildRegistryWithoutWaitAction()
	{
		var actions = _fixture.AppConfiguration.Actions
			.Where(pair => pair.Key != RecipeTestDriver.WaitActionId)
			.ToDictionary(pair => pair.Key, pair => pair.Value);

		return new RecipeMetadataRegistry(_fixture.AppConfiguration with { Actions = actions });
	}

	[AvaloniaFact]
	public void FlipWhoseIncomingBuildThrows_KeepsTheOutgoingSurfaceLive()
	{
		var registry = BuildRegistryWithoutWaitAction();
		var transposed = new TransposedRecipeGridSurface(
			_fixture.Coordinator,
			_fixture.RunStateHolder,
			_fixture.EditGate,
			registry,
			new ComboBoxItemsProvider(registry),
			_fixture.AppConfiguration.GridStyle,
			_fixture.MessagePanel,
			_fixture.ChangeMarkHistory,
			ImmediateScheduler.Instance,
			NullLogger<TransposedRecipeGridSurface>.Instance);
		using var disposeTransposed = transposed;
		var router = _fixture.ConnectSurfaces(_fixture.CreateCanonicalSurface(), transposed);
		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId);
		router.Initialize();
		router.UpdateSelection([1]);

		var flip = router.ToggleOrientation;

		flip.Should().Throw<UnknownActionKeyException>();
		router.Orientation.Should().Be(GridOrientation.RowsAsSteps);
		router.CanonicalSurface.StepCount.Should().Be(2);
		router.SelectedStepIndices.Should().Equal(1);
		transposed.StepCount.Should().Be(0, "the failed build releases the rows it made");
		_fixture.Coordinator.AppendStep(RecipeTestDriver.WaitActionId);
		router.CanonicalSurface.StepCount.Should().Be(3, "the outgoing surface follows edits again");
	}

	// The seeded step's action is missing from the surface's registry; a known one takes its place.
	private void ActivateWithOneKnownStep(IRecipeGridSurface surface)
	{
		_fixture.Coordinator.NewRecipe();
		surface.Initialize();
		_fixture.Coordinator.AppendStep(RecipeTestDriver.WithGroupActionId);
	}
}
