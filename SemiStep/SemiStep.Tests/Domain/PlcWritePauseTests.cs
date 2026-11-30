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
		_plc.Initialize();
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
		_syncService.EndWritePauseWithoutWrite();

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
		_plc.RegisterReconnectApplyCallback(recipe => Task.FromResult(_plc.ApplyRecipeFromPlc(recipe).ToResult()));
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
		_plc.RegisterReconnectApplyCallback(recipe => Task.FromResult(_plc.ApplyRecipeFromPlc(recipe).ToResult()));
		await EnableAsync();

		await CompareAsync(() => !_plc.IsSyncEnabled);

		await WaitAsync(() => !_turnOffReasons.IsEmpty);
		_turnOffReasons.OfType<PlcRecipeNotLoadedError>().Should().ContainSingle();
		_syncService.WritePauseEnds.Should().BeEmpty();
		_session.Current.StepCount.Should().Be(0);
	}

	[Fact]
	public async Task ReconnectTake_CallbackThatThrows_TurnsSyncOff()
	{
		ArrangeReconnectTake();
		_plc.RegisterReconnectApplyCallback(_ => throw new InvalidOperationException("apply blew up"));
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

		await WaitAsync(() => !_plc.IsSyncEnabled);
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

		var result = _plc.ResolveConflict(stale.ComparisonId, PlcConflictAnswer.KeepLocal);

		result.Value.Should().BeFalse();
		_syncService.WritePauseEnds.Should().BeEmpty();
		_plc.ResolveConflict(_conflicts.Last().ComparisonId, PlcConflictAnswer.KeepLocal).IsSuccess.Should().BeTrue();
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

		_plc.ResolveConflict(_conflicts.Single().ComparisonId, PlcConflictAnswer.KeepLocal).IsSuccess.Should().BeTrue();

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

		var result = _plc.ResolveConflict(_conflicts.Single().ComparisonId, PlcConflictAnswer.TakePlc);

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

		_plc.ResolveConflict(_conflicts.Single().ComparisonId, answer).IsSuccess.Should().BeTrue();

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
		var result = _plc.ResolveConflict(_conflicts.Single().ComparisonId, PlcConflictAnswer.KeepLocal);

		result.Value.Should().BeFalse();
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

		var answer = () => _plc.ResolveConflict(_conflicts.Single().ComparisonId, PlcConflictAnswer.TakePlc);

		answer.Should().NotThrow().Which.IsFailed.Should().BeTrue();
		await WaitAsync(() => !_plc.IsSyncEnabled && !_turnOffReasons.IsEmpty);
		_turnOffReasons.OfType<PlcRecipeNotLoadedError>().Should().ContainSingle();
	}

	[Fact]
	public async Task ReconnectTake_AfterOpenLandedBeforeIt_RaisesTheConflictInstead()
	{
		var plcRecipe = ArrangeReconnectTake();
		var openedRecipe = RecipeStubs.WithSteps(WaitActionId, 1);
		_plc.RegisterReconnectApplyCallback(recipe =>
		{
			_session.LoadAsCurrent(openedRecipe).IsSuccess.Should().BeTrue();
			_session.MarkSaved();
			return Task.FromResult(_plc.ApplyRecipeFromPlc(recipe).ToResult());
		});
		await EnableAsync();

		await CompareAsync(() => !_conflicts.IsEmpty);
		await WaitForOutcomeAsync(PlcReconciliationOutcome.ConflictRaised);

		_conflicts.Single().Plc.Should().BeSameAs(plcRecipe);
		_session.Current.StepCount.Should().Be(1, "the opened recipe stays");
		_syncService.WritePauseEnds.Should().BeEmpty();
		_plc.IsSyncEnabled.Should().BeTrue();
		_plc.ResolveConflict(_conflicts.Single().ComparisonId, PlcConflictAnswer.KeepLocal).IsSuccess.Should().BeTrue();
		_syncService.WritePauseEnds.Should().ContainSingle("the conflict takes its answer");
	}

	/// <summary>Dismisses a conflict, so the app turns sync off, and holds that turn-off at its wait for a write.</summary>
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
