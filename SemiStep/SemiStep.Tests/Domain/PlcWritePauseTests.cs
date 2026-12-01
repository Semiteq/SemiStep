using System.Collections.Concurrent;

using AwesomeAssertions;

using FluentResults;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using SemiStep.Core.Configuration.Facade;
using SemiStep.Core.Plc;
using SemiStep.Core.Plc.Configuration;
using SemiStep.Core.Plc.S7.Protocol;
using SemiStep.Core.Plc.State;
using SemiStep.Core.Plc.Sync;
using SemiStep.Core.Plc.Sync.Ownership;
using SemiStep.Core.Recipes;
using SemiStep.Core.Recipes.Clipboard;
using SemiStep.Core.Recipes.Import;
using SemiStep.Tests.Helpers;

using Xunit;

namespace SemiStep.Tests.Domain;

/// <summary>Which end of the write pause each comparison outcome picks, and which comparison IDs still count.</summary>
[Trait("Component", "Domain")]
[Trait("Area", "WritePause")]
[Trait("Category", "Integration")]
public sealed class PlcWritePauseTests : IAsyncLifetime
{
	private const int WaitActionId = 10;

	public enum ComparisonFailure
	{
		VersionRead,
		ManagingAreaRead,
		RecipeRead,
		Throws
	}

	private readonly StubS7Service _s7Service = new();
	private readonly StubPlcSyncService _syncService = new();
	private readonly ConcurrentQueue<IError> _turnOffReasons = new();
	private readonly ConcurrentQueue<PlcRecipeConflict> _conflicts = new();
	private readonly RecordingLogger<PlcLifecycleManager> _logger = new();
	private ServiceProvider _services = null!;
	private PlcLifecycleManager _plc = null!;
	private RecipeSession _session = null!;
	private IDisposable? _turnOffSubscription;

	private static CancellationToken TestToken => TestContext.Current.CancellationToken;

	public async ValueTask InitializeAsync()
	{
		var loaded = await ConfigFacade.LoadAndValidateAsync(TestConfigLocator.GetConfigDirectory("Standard"));
		_services = new ServiceCollection()
			.AddLogging()
			.AddSingleton<ILogger<PlcLifecycleManager>>(_logger)
			.AddSingleton(loaded.Value)
			.AddRecipe()
			.AddPlc()
			.AddCsv()
			.AddClipboard()
			.AddSingleton<IS7Connection>(_s7Service)
			.AddSingleton<IS7Reader>(_s7Service)
			.AddSingleton<IS7ExecutionStream>(_s7Service)
			.AddSingleton<IPlcSyncService>(_syncService)
			.AddSingleton<IPlcSyncOwnership, StubPlcSyncOwnership>()
			.BuildServiceProvider();

		_session = _services.GetRequiredService<RecipeSession>();
		_plc = _services.GetRequiredService<PlcLifecycleManager>();
		_session.Reset();
		_plc.PlcRecipeConflictDetected += _conflicts.Enqueue;
		_turnOffSubscription = _plc.SyncTurnOffs.Subscribe(_turnOffReasons.Enqueue);
	}

	public async ValueTask DisposeAsync()
	{
		_turnOffSubscription?.Dispose();
		_plc.Dispose();
		_s7Service.Dispose();
		await _services.DisposeAsync();
	}

	[Fact]
	public async Task SyncOn_StartsAWritePause()
	{
		await EnableAsync();

		_syncService.IsWritePaused.Should().BeTrue();
		_syncService.WritePauseEnds.Should().BeEmpty("no comparison ran yet");
	}

	[Fact]
	public async Task LinkDrop_StartsAWritePause()
	{
		await EnableAsync();
		_syncService.EndWritePauseInSync();

		_s7Service.RaiseStateChanged(PlcConnectionState.Disconnected);

		_syncService.IsWritePaused.Should().BeTrue();
	}

	[Theory]
	[InlineData(false, 0)]
	[InlineData(true, 0)]
	[InlineData(true, -1)]
	public async Task Comparison_PlcUncommittedEmptyOrIdentical_EndsThePauseWithAWrite(bool committed, int plcSteps)
	{
		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		_s7Service.ManagingAreaToReturn = new PlcManagingAreaState(committed, RecipeLines: 1);
		_s7Service.RecipeToReturn = plcSteps < 0 ? RecipeStubs.DeepCopy(_session.Current) : Recipe.Empty;
		await EnableAsync();

		await CompareAsync(() => _syncService.WritePauseEnds.Count > 0);

		_syncService.WritePauseEnds.Should().ContainSingle().Which.Recipe.Should().BeSameAs(_session.Current);
		_syncService.IsWritePaused.Should().BeFalse();
	}

	[Fact]
	public async Task Comparison_RecipesDiffer_RaisesAConflict_AndKeepsThePause()
	{
		ArrangeConflict();
		await EnableAsync();

		await CompareAsync(() => !_conflicts.IsEmpty);

		_syncService.IsWritePaused.Should().BeTrue();
		_syncService.WritePauseEnds.Should().BeEmpty();
	}

	[Fact]
	public async Task ReconnectTake_EndsThePauseWithoutAWrite()
	{
		var plcRecipe = ArrangeReconnectTake();
		_plc.ReconnectRecipeAvailable += recipe => _plc.ApplyRecipeFromPlc(recipe, isAppFlowRunning: false);
		await EnableAsync();

		await CompareAsync(() => _syncService.WritePauseEnds.Count > 0);

		_syncService.WritePauseEnds.Should().ContainSingle().Which.Recipe.Should().BeNull();
		_session.Current.StepCount.Should().Be(plcRecipe.StepCount);
		_plc.IsSyncEnabled.Should().BeTrue();
	}

	[Fact]
	public async Task ReconnectTake_FailingTheCheck_TurnsSyncOff()
	{
		_s7Service.ManagingAreaToReturn = new PlcManagingAreaState(Committed: true, RecipeLines: 5);
		_s7Service.RecipeToReturn = RecipeStubs.LoopsNestedDeeperThanLimit();
		_plc.ReconnectRecipeAvailable += recipe => _plc.ApplyRecipeFromPlc(recipe, isAppFlowRunning: false);
		await EnableAsync();

		await CompareAsync(() => !_plc.IsSyncEnabled);

		await WaitAsync(() => !_turnOffReasons.IsEmpty);
		_turnOffReasons.OfType<PlcRecipeNotLoadedError>().Should().ContainSingle();
		_syncService.WritePauseEnds.Should().BeEmpty();
		_session.Current.StepCount.Should().Be(0);
	}

	[Fact]
	public async Task ReconnectTake_AbandonedByTheUi_TurnsSyncOff()
	{
		ArrangeReconnectTake();
		var heldTakes = new ConcurrentQueue<Recipe>();
		_plc.ReconnectRecipeAvailable += heldTakes.Enqueue;
		await EnableAsync();
		await CompareAsync(() => !heldTakes.IsEmpty);

		_plc.AbandonReconnectRecipe(heldTakes.Single(), new Error("the UI failed before the take"));

		await WaitAsync(() => !_plc.IsSyncEnabled && !_turnOffReasons.IsEmpty);
		_turnOffReasons.OfType<PlcRecipeNotLoadedError>().Should().ContainSingle();
		_syncService.WritePauseEnds.Should().BeEmpty();
		_session.Current.StepCount.Should().Be(0);
	}

	[Fact]
	public async Task ReconnectTake_AbandonedAfterItWasTaken_ChangesNothing()
	{
		var plcRecipe = ArrangeReconnectTake();
		var takes = new ConcurrentQueue<Recipe>();
		_plc.ReconnectRecipeAvailable += recipe =>
		{
			_plc.ApplyRecipeFromPlc(recipe, isAppFlowRunning: false);
			takes.Enqueue(recipe);
		};
		await EnableAsync();
		await CompareAsync(() => !takes.IsEmpty);

		_plc.AbandonReconnectRecipe(takes.Single(), new Error("a UI step after the take failed"));

		_plc.IsSyncEnabled.Should().BeTrue();
		_turnOffReasons.Should().BeEmpty();
		_session.Current.StepCount.Should().Be(plcRecipe.StepCount);
	}

	[Fact]
	public async Task ReconnectTake_HandlerThatThrows_TurnsSyncOff()
	{
		ArrangeReconnectTake();
		_plc.ReconnectRecipeAvailable += _ => throw new InvalidOperationException("apply blew up");
		await EnableAsync();

		await CompareAsync(() => !_plc.IsSyncEnabled);

		await WaitAsync(() => !_turnOffReasons.IsEmpty);
		_turnOffReasons.OfType<PlcRecipeNotLoadedError>().Should().ContainSingle();
	}

	[Theory]
	[InlineData(ComparisonFailure.VersionRead)]
	[InlineData(ComparisonFailure.ManagingAreaRead)]
	[InlineData(ComparisonFailure.RecipeRead)]
	[InlineData(ComparisonFailure.Throws)]
	public async Task Comparison_ReadThatFailsOrThrows_DeclaresLinkLoss_AndKeepsThePause(ComparisonFailure failure)
	{
		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		await EnableAsync();
		ArrangeFailure(failure);

		await CompareAsync(() => _s7Service.DeclareLinkLostCallCount > 0);

		_s7Service.DeclareLinkLostCallCount.Should().Be(1);
		_syncService.WritePauseEnds.Should().BeEmpty("nothing is written after a failed read");
		_syncService.IsWritePaused.Should().BeTrue();
		_plc.IsSyncEnabled.Should().BeTrue();
	}

	[Fact]
	public async Task ThreeFailedComparisonsInARow_TurnSyncOff()
	{
		await EnableAsync();

		for (var attempt = 1; attempt <= PlcLifecycleManager.FailedComparisonLimit; attempt++)
		{
			await CompareAsync(() => _s7Service.DeclareLinkLostCallCount == attempt || !_plc.IsSyncEnabled);
		}

		await WaitAsync(() => !_plc.IsSyncEnabled && !_turnOffReasons.IsEmpty);
		_turnOffReasons.OfType<ComparisonReadsFailedError>().Should().ContainSingle();
		_s7Service.DeclareLinkLostCallCount.Should().Be(PlcLifecycleManager.FailedComparisonLimit - 1,
			"the third failure turns sync off instead of reconnecting");
	}

	[Fact]
	public async Task TwoFailures_ThenADecision_ResetTheCount()
	{
		await EnableAsync();
		await CompareAsync(() => _s7Service.DeclareLinkLostCallCount == 1);
		await CompareAsync(() => _s7Service.DeclareLinkLostCallCount == 2);
		_s7Service.ManagingAreaToReturn = new PlcManagingAreaState(Committed: false, RecipeLines: 0);
		await CompareAsync(() => _syncService.WritePauseEnds.Count == 1);
		_s7Service.ManagingAreaToReturn = null;

		await CompareAsync(() => _s7Service.DeclareLinkLostCallCount == 3);
		await CompareAsync(() => _s7Service.DeclareLinkLostCallCount == 4);

		_plc.IsSyncEnabled.Should().BeTrue();
	}

	[Fact]
	public async Task LinkDropBeforeTheFailedRead_CountsTheComparisonOnce()
	{
		await EnableAsync();
		await CompareAsync(() => _s7Service.DeclareLinkLostCallCount == 1);
		await CompareAsync(() => _s7Service.DeclareLinkLostCallCount == 2);

		// The third comparison is cut by a drop that arrives before its failed read returns, as the
		// transport deadline does on another thread.
		var gate = new ReadGate();
		_s7Service.ManagingAreaReadGate = gate;
		_s7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await gate.Entered.WaitAsync(TestToken);
		_s7Service.RaiseStateChanged(PlcConnectionState.Disconnected);
		gate.Release();

		// The turn-off clears the sync flag before it publishes its reason, so the wait is on the reason.
		await WaitAsync(() => !_turnOffReasons.IsEmpty);
		await WaitForOutcomeAsync(PlcReconciliationOutcome.Stale);
		_plc.IsSyncEnabled.Should().BeFalse();
		_turnOffReasons.OfType<ComparisonReadsFailedError>().Should().ContainSingle();
		_s7Service.DeclareLinkLostCallCount.Should().Be(2, "the late failed read is stale and closes nothing");
	}

	[Fact]
	public async Task VersionMismatchOnReconnect_TurnsSyncOff_WithTheVersionMessage()
	{
		await EnableAsync();
		_s7Service.ProtocolVersionToReturn = Result.Ok(ProtocolConstants.ProtocolVersion + 1);

		await CompareAsync(() => !_plc.IsSyncEnabled);

		await WaitAsync(() => !_turnOffReasons.IsEmpty);
		_turnOffReasons.OfType<ProtocolVersionMismatchError>().Should().ContainSingle();
		_s7Service.ReadManagingAreaCallCount.Should().Be(0);
		_syncService.WritePauseEnds.Should().BeEmpty();
		_s7Service.DeclareLinkLostCallCount.Should().Be(0, "a mismatch is not a link loss");
	}

	[Fact]
	public async Task FirstConnectComparison_RunsAfterTheEnableVersionRead_AndSkipsItsOwn()
	{
		_s7Service.ManagingAreaToReturn = new PlcManagingAreaState(Committed: false, RecipeLines: 0);
		_s7Service.RaiseConnectedDuringConnect = true;

		await EnableAsync();
		await WaitAsync(() => _syncService.WritePauseEnds.Count > 0);

		_s7Service.ReadProtocolVersionCallCount.Should().Be(1, "the comparison reuses the enable version read");
	}

	[Fact]
	public async Task ResultOfAComparisonCutByALinkDrop_IsIgnored()
	{
		_s7Service.ManagingAreaToReturn = new PlcManagingAreaState(Committed: false, RecipeLines: 0);
		await EnableAsync();
		var gate = new ReadGate();
		_s7Service.ManagingAreaReadGate = gate;

		_s7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await gate.Entered.WaitAsync(TestToken);
		_s7Service.RaiseStateChanged(PlcConnectionState.Disconnected);
		gate.Release();
		await WaitForOutcomeAsync(PlcReconciliationOutcome.Stale);

		_syncService.WritePauseEnds.Should().BeEmpty("the drop made the comparison stale");
		_syncService.IsWritePaused.Should().BeTrue();
	}

	[Fact]
	public async Task AnswerToAConflictANewerComparisonReplaced_WritesNothing()
	{
		ArrangeConflict();
		await EnableAsync();
		await CompareAsync(() => _conflicts.Count == 1);
		await CompareAsync(() => _conflicts.Count == 2);
		var stale = _conflicts.First();

		_plc.ResolveConflict(stale.ComparisonId, PlcConflictAnswer.KeepLocal);

		_syncService.WritePauseEnds.Should().BeEmpty();
		_plc.ResolveConflict(_conflicts.Last().ComparisonId, PlcConflictAnswer.KeepLocal);
		_syncService.WritePauseEnds.Should().ContainSingle("the current conflict still takes its answer");
	}

	[Fact]
	public async Task AnswerToAConflict_CountsOnce()
	{
		ArrangeConflict();
		await EnableAsync();
		await CompareAsync(() => !_conflicts.IsEmpty);
		var conflict = _conflicts.Single();

		_plc.ResolveConflict(conflict.ComparisonId, PlcConflictAnswer.KeepLocal);
		_plc.ResolveConflict(conflict.ComparisonId, PlcConflictAnswer.Dismissed);

		_syncService.WritePauseEnds.Should().ContainSingle();
		_logger.Snapshot().Should().ContainSingle(entry => entry.Message.Contains("Dismissed ignored"),
			"the second answer found no conflict to end, so it posted no turn-off");
	}

	[Fact]
	public async Task KeepLocal_EndsThePauseWithAWrite()
	{
		ArrangeConflict();
		await EnableAsync();
		await CompareAsync(() => !_conflicts.IsEmpty);

		_plc.ResolveConflict(_conflicts.Single().ComparisonId, PlcConflictAnswer.KeepLocal);

		_syncService.WritePauseEnds.Should().ContainSingle().Which.Recipe.Should().BeSameAs(_session.Current);
	}

	[Fact]
	public async Task TakePlc_FailingTheCheck_TurnsSyncOff()
	{
		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		_s7Service.ManagingAreaToReturn = new PlcManagingAreaState(Committed: true, RecipeLines: 5);
		_s7Service.RecipeToReturn = RecipeStubs.LoopsNestedDeeperThanLimit();
		await EnableAsync();
		await CompareAsync(() => !_conflicts.IsEmpty);

		var result = TakeConflict(_conflicts.Single());

		result.IsFailed.Should().BeTrue();
		await WaitAsync(() => !_plc.IsSyncEnabled && !_turnOffReasons.IsEmpty);
		_turnOffReasons.OfType<PlcRecipeNotLoadedError>().Should().ContainSingle();
		_syncService.WritePauseEnds.Should().BeEmpty();
	}

	[Theory]
	[InlineData(PlcConflictAnswer.Dismissed)]
	[InlineData(PlcConflictAnswer.DialogShowFailed)]
	public async Task ConflictEndedWithoutAChoice_TurnsSyncOff(PlcConflictAnswer answer)
	{
		ArrangeConflict();
		await EnableAsync();
		await CompareAsync(() => !_conflicts.IsEmpty);

		_plc.ResolveConflict(_conflicts.Single().ComparisonId, answer);

		await WaitAsync(() => !_plc.IsSyncEnabled && !_turnOffReasons.IsEmpty);
		_turnOffReasons.OfType<ConflictUnresolvedError>().Should().ContainSingle()
			.Which.DialogShowFailed.Should().Be(answer == PlcConflictAnswer.DialogShowFailed);
		_syncService.WritePauseEnds.Should().BeEmpty();
	}

	[Fact]
	public async Task SwitchPressedOnDuringAnAppTurnOff_ActsAfterIt()
	{
		var pendingWrite = await HoldAnAppTurnOffAsync();

		var enable = _plc.EnableSync(PlcConfiguration.Default);
		enable.IsCompleted.Should().BeFalse("sync on waits for the turn-off in progress");

		pendingWrite.SetResult();
		(await enable.WaitAsync(TimeSpan.FromSeconds(10), TestToken)).IsSuccess.Should().BeTrue();

		_plc.IsSyncEnabled.Should().BeTrue("the press acted after the app turned sync off");
		_turnOffReasons.OfType<ConflictUnresolvedError>().Should().ContainSingle();
		_s7Service.ConnectCallCount.Should().Be(2);
	}

	[Fact]
	public async Task SwitchPressedOffDuringAnAppTurnOff_FindsSyncOff_AndDoesNothing()
	{
		var pendingWrite = await HoldAnAppTurnOffAsync();

		var disable = _plc.DisableSync();
		pendingWrite.SetResult();
		await disable.WaitAsync(TimeSpan.FromSeconds(10), TestToken);

		_plc.IsSyncEnabled.Should().BeFalse();
		_s7Service.DisconnectCallCount.Should().Be(1, "only the app turn-off disconnected");
	}

	[Fact]
	public async Task ConnectedRaisedAsSyncTurnsOff_StartsNoComparison()
	{
		_s7Service.ManagingAreaToReturn = new PlcManagingAreaState(Committed: false, RecipeLines: 0);
		await EnableAsync();
		Task? disable = null;
		_syncService.OnNextIsSyncEnabledRead = () => disable = _plc.DisableSync();

		_s7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await disable!.WaitAsync(TestToken);

		_s7Service.ReadManagingAreaCallCount.Should().Be(0, "no comparison starts after sync off");
		_syncService.WritePauseEnds.Should().BeEmpty();
		_conflicts.Should().BeEmpty();
	}

	[Fact]
	public async Task SyncOff_MakesARunningComparisonStale()
	{
		await EnableAsync();
		var gate = new ReadGate();
		_s7Service.ManagingAreaReadGate = gate;
		_s7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await gate.Entered.WaitAsync(TestToken);

		await _plc.DisableSync();
		gate.Release();
		await WaitForOutcomeAsync(PlcReconciliationOutcome.Stale);

		_s7Service.DeclareLinkLostCallCount.Should().Be(0, "a stale failed read closes nothing");
		_syncService.WritePauseEnds.Should().BeEmpty();
	}

	[Fact]
	public async Task AnswerClickedBeforeALinkDrop_WritesNothing()
	{
		ArrangeConflict();
		await EnableAsync();
		await CompareAsync(() => !_conflicts.IsEmpty);

		_s7Service.RaiseStateChanged(PlcConnectionState.Disconnected);
		_plc.ResolveConflict(_conflicts.Single().ComparisonId, PlcConflictAnswer.KeepLocal);

		_syncService.WritePauseEnds.Should().BeEmpty();
		_syncService.IsWritePaused.Should().BeTrue();
	}

	[Fact]
	public async Task ConflictHandlerThatThrows_TurnsSyncOff_AsADialogNotShown()
	{
		ArrangeConflict();
		_plc.PlcRecipeConflictDetected += _ => throw new InvalidOperationException("dialog wiring failed");
		await EnableAsync();

		await CompareAsync(() => !_plc.IsSyncEnabled && !_turnOffReasons.IsEmpty);

		_turnOffReasons.OfType<ConflictUnresolvedError>().Should().ContainSingle()
			.Which.DialogShowFailed.Should().BeTrue();
		_syncService.WritePauseEnds.Should().BeEmpty();
	}

	[Fact]
	public async Task TakePlc_ThatThrows_TurnsSyncOff()
	{
		ArrangeConflict();
		await EnableAsync();
		await CompareAsync(() => !_conflicts.IsEmpty);
		_syncService.OnNextNotifyRecipeChanged = () => throw new InvalidOperationException("sync notify failed");

		var answer = () => TakeConflict(_conflicts.Single());

		answer.Should().NotThrow().Which.IsFailed.Should().BeTrue();
		await WaitAsync(() => !_plc.IsSyncEnabled && !_turnOffReasons.IsEmpty);
		_turnOffReasons.OfType<PlcRecipeNotLoadedError>().Should().ContainSingle();
	}

	[Fact]
	public async Task ReconnectTake_AfterOpenLandedBeforeIt_RaisesTheConflictInstead()
	{
		var plcRecipe = ArrangeReconnectTake();
		var openedRecipe = RecipeStubs.WithSteps(WaitActionId, 1);
		_plc.ReconnectRecipeAvailable += recipe =>
		{
			_session.LoadAsCurrent(openedRecipe).IsSuccess.Should().BeTrue();
			_session.MarkSaved();
			_plc.ApplyRecipeFromPlc(recipe, isAppFlowRunning: false);
		};
		await EnableAsync();

		await CompareAsync(() => !_conflicts.IsEmpty);
		await WaitForOutcomeAsync(PlcReconciliationOutcome.ConflictRaised);

		_conflicts.Single().Plc.Should().BeSameAs(plcRecipe);
		_session.Current.StepCount.Should().Be(1, "the opened recipe stays");
		_syncService.WritePauseEnds.Should().BeEmpty();
		_plc.IsSyncEnabled.Should().BeTrue();
		_plc.ResolveConflict(_conflicts.Single().ComparisonId, PlcConflictAnswer.KeepLocal);
		_syncService.WritePauseEnds.Should().ContainSingle("the conflict takes its answer");
	}

	[Fact]
	public async Task ConflictTake_TakesTheRecipeReadAgain_NotTheOneTheComparisonOffered()
	{
		ArrangeConflict();
		await EnableAsync();
		await CompareAsync(() => !_conflicts.IsEmpty);
		var newerPlcRecipe = RecipeStubs.WithSteps(WaitActionId, 3);
		_s7Service.RecipeToReturn = newerPlcRecipe;

		var result = await TakeAfterReadAsync(_conflicts.Single());

		result.Value.Should().Be(PlcTakeOutcome.Replaced);
		_session.Current.StepCount.Should().Be(newerPlcRecipe.StepCount);
		_syncService.WritePauseEnds.Should().ContainSingle().Which.Recipe.Should().BeNull("nothing is written back");
	}

	[Fact]
	public async Task ConflictTake_FailedRead_EndsTheConflict_AndDeclaresLinkLoss()
	{
		ArrangeConflict();
		await EnableAsync();
		await CompareAsync(() => !_conflicts.IsEmpty);
		var screenRecipe = _session.Current;
		_s7Service.ManagingAreaToReturn = null;

		var result = await TakeAfterReadAsync(_conflicts.Single());

		result.HasError<PlcTakeReadFailedError>().Should().BeTrue();
		_s7Service.DeclareLinkLostCallCount.Should().Be(1);
		_session.Current.Should().BeSameAs(screenRecipe);
		_plc.ResolveConflict(_conflicts.Single().ComparisonId, PlcConflictAnswer.KeepLocal);
		_syncService.WritePauseEnds.Should().BeEmpty("the failed read ended the conflict");
		_plc.IsSyncEnabled.Should().BeTrue();
	}

	[Fact]
	public async Task ConflictTake_FailedReadOfAStaleConflict_StillFails_AndDeclaresNothing()
	{
		ArrangeConflict();
		await EnableAsync();
		await CompareAsync(() => !_conflicts.IsEmpty);
		_s7Service.RaiseStateChanged(PlcConnectionState.Disconnected);

		var result = _plc.TakeConflictRecipe(
			_conflicts.Single().ComparisonId,
			_session.Current,
			Result.Fail<Recipe>("read failed"));

		result.HasError<PlcTakeReadFailedError>().Should().BeTrue("the operator still learns the read failed");
		_s7Service.DeclareLinkLostCallCount.Should().Be(0);
	}

	[Fact]
	public async Task ConflictTake_SuccessfulReadOfAStaleConflict_TakesNothing()
	{
		ArrangeConflict();
		await EnableAsync();
		await CompareAsync(() => !_conflicts.IsEmpty);
		var screenRecipe = _session.Current;
		var read = await _plc.ReadRecipeForTakeAsync(TestToken);
		_s7Service.RaiseStateChanged(PlcConnectionState.Disconnected);

		var result = _plc.TakeConflictRecipe(_conflicts.Single().ComparisonId, screenRecipe, read);

		result.Value.Should().Be(PlcTakeOutcome.NotReplaced);
		_session.Current.Should().BeSameAs(screenRecipe);
		_syncService.WritePauseEnds.Should().BeEmpty();
		_plc.IsConflictCurrent(_conflicts.Single().ComparisonId).Should().BeFalse();
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ConflictTake_PlcRecipeGone_EndsWithAWriteOfTheScreenRecipe(bool committed)
	{
		ArrangeConflict();
		await EnableAsync();
		await CompareAsync(() => !_conflicts.IsEmpty);
		var screenRecipe = _session.Current;
		_s7Service.ManagingAreaToReturn = new PlcManagingAreaState(committed, RecipeLines: 0);
		_s7Service.RecipeToReturn = Recipe.Empty;

		var result = await TakeAfterReadAsync(_conflicts.Single());

		result.Value.Should().Be(PlcTakeOutcome.NotReplaced);
		result.Successes.OfType<PlcRecipeAbsentWarning>().Should().ContainSingle();
		_session.Current.Should().BeSameAs(screenRecipe);
		_syncService.WritePauseEnds.Should().ContainSingle().Which.Recipe.Should().BeSameAs(screenRecipe);
	}

	[Fact]
	public async Task ConflictTake_PlcRecipeNowIdentical_EndsInSyncWithoutAWrite()
	{
		ArrangeConflict();
		await EnableAsync();
		await CompareAsync(() => !_conflicts.IsEmpty);
		var screenRecipe = _session.Current;
		_s7Service.RecipeToReturn = RecipeStubs.DeepCopy(screenRecipe);

		var result = await TakeAfterReadAsync(_conflicts.Single());

		result.Value.Should().Be(PlcTakeOutcome.NotReplaced);
		_session.Current.Should().BeSameAs(screenRecipe);
		_syncService.WritePauseEnds.Should().ContainSingle().Which.Recipe.Should().BeNull();
		_syncService.Snapshot.SyncStatus.Should().Be(PlcSyncStatus.Synced);
	}

	[Fact]
	public async Task ConflictTake_ScreenChangedSinceTheAnswer_KeepsTheOffer()
	{
		ArrangeConflict();
		await EnableAsync();
		await CompareAsync(() => !_conflicts.IsEmpty);
		var answeredScreen = _session.Current;
		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		var read = await _plc.ReadRecipeForTakeAsync(TestToken);

		var changed = _plc.TakeConflictRecipe(_conflicts.Single().ComparisonId, answeredScreen, read);

		changed.Value.Should().Be(PlcTakeOutcome.ScreenChanged);
		_syncService.WritePauseEnds.Should().BeEmpty();
		_plc.TakeConflictRecipe(_conflicts.Single().ComparisonId, _session.Current, read)
			.Value.Should().Be(PlcTakeOutcome.Replaced, "the offer stayed for the new answer");
	}

	/// <summary>
	/// Dismisses a conflict, so the app turns sync off, and holds that turn-off at its wait for a write.
	/// </summary>
	private async Task<TaskCompletionSource> HoldAnAppTurnOffAsync()
	{
		ArrangeConflict();
		await EnableAsync();
		await CompareAsync(() => !_conflicts.IsEmpty);
		var pendingWrite = new TaskCompletionSource();
		_syncService.PendingSync = pendingWrite.Task;
		_plc.ResolveConflict(_conflicts.Single().ComparisonId, PlcConflictAnswer.Dismissed);
		await WaitAsync(() => !_plc.IsSyncEnabled);

		return pendingWrite;
	}

	private void ArrangeConflict()
	{
		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		_s7Service.ManagingAreaToReturn = new PlcManagingAreaState(Committed: true, RecipeLines: 1);
		_s7Service.RecipeToReturn = RecipeStubs.WithSteps(WaitActionId, 1);
	}

	private Recipe ArrangeReconnectTake()
	{
		var plcRecipe = RecipeStubs.WithSteps(WaitActionId, 2);
		_s7Service.ManagingAreaToReturn = new PlcManagingAreaState(Committed: true, RecipeLines: 2);
		_s7Service.RecipeToReturn = plcRecipe;

		return plcRecipe;
	}

	private void ArrangeFailure(ComparisonFailure failure)
	{
		switch (failure)
		{
			case ComparisonFailure.VersionRead:
				_s7Service.ProtocolVersionToReturn = Result.Fail<int>("version read failed");
				break;
			case ComparisonFailure.ManagingAreaRead:
				break;
			case ComparisonFailure.RecipeRead:
				_s7Service.ManagingAreaToReturn = new PlcManagingAreaState(Committed: true, RecipeLines: 1);
				break;
			case ComparisonFailure.Throws:
				_s7Service.ManagingAreaReadException = new InvalidOperationException("comparison blew up");
				break;
			default:
				throw new ArgumentOutOfRangeException(nameof(failure), failure, "Not a failed read");
		}
	}

	private async Task<Result<PlcTakeOutcome>> TakeAfterReadAsync(PlcRecipeConflict conflict)
	{
		var read = await _plc.ReadRecipeForTakeAsync(TestToken);
		return _plc.TakeConflictRecipe(conflict.ComparisonId, _session.Current, read);
	}

	private Result<PlcTakeOutcome> TakeConflict(PlcRecipeConflict conflict)
	{
		return _plc.TakeConflictRecipe(conflict.ComparisonId, _session.Current, Result.Ok(conflict.Plc));
	}

	private async Task EnableAsync()
	{
		(await _plc.EnableSync(PlcConfiguration.Default)).IsSuccess.Should().BeTrue();
	}

	private async Task CompareAsync(Func<bool> until)
	{
		_s7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await WaitAsync(until);
	}

	private Task WaitForOutcomeAsync(PlcReconciliationOutcome outcome)
	{
		return WaitAsync(() => _logger.Snapshot().Any(entry =>
			entry.Message.StartsWith(PlcLifecycleManager.ReconciliationOutcomePrefix, StringComparison.Ordinal)
			&& outcome.Equals(entry.Properties.GetValueOrDefault(nameof(PlcReconciliationResult.Outcome)))));
	}

	private static Task WaitAsync(Func<bool> predicate)
	{
		return TestHelpers.WaitUntilAsync(predicate, TestToken);
	}
}
