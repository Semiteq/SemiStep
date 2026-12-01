using System.Collections.Concurrent;

using AwesomeAssertions;

using FluentResults;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using SemiStep.Core.Configuration;
using SemiStep.Core.Configuration.Facade;
using SemiStep.Core.Plc;
using SemiStep.Core.Plc.S7.Protocol;
using SemiStep.Core.Plc.S7.Serialization;
using SemiStep.Core.Plc.State;
using SemiStep.Core.Plc.Sync;
using SemiStep.Core.Plc.Sync.Ownership;
using SemiStep.Core.Recipes;
using SemiStep.Core.Recipes.Clipboard;
using SemiStep.Core.Recipes.Import;
using SemiStep.Tests.Helpers;
using SemiStep.Tests.S7.Helpers;

using Xunit;

namespace SemiStep.Tests.Domain;

/// <summary>The "in sync" query and the send-now call at exit, with the real sync coordinator.</summary>
[Trait("Component", "Domain")]
[Trait("Area", "ExitSend")]
[Trait("Category", "Integration")]
public sealed class PlcExitSendTests : IAsyncLifetime
{
	private const int WaitActionId = 10;
	private const int ForLoopActionId = 20;

	private static readonly TimeSpan _syncTimeout = TimeSpan.FromSeconds(5);
	private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(20);

	// Past the 1 s debounce, so a second write the send failed to replace would have started.
	private static readonly TimeSpan _quietPeriod = TimeSpan.FromMilliseconds(1500);

	private readonly StubS7Service _s7Service = new();
	private readonly StoringS7Transport _transport = new();
	private readonly ConcurrentQueue<PlcSyncStatus> _statuses = new();
	private ServiceProvider _services = null!;
	private PlcLifecycleManager _plc = null!;
	private RecipeSession _session = null!;
	private PlcTransactionExecutor _executor = null!;
	private AppConfiguration _configuration = null!;
	private IDisposable? _subscription;

	private static CancellationToken TestToken => TestContext.Current.CancellationToken;

	private int WriteCount => _statuses.Count(status => status == PlcSyncStatus.Syncing);

	public async ValueTask InitializeAsync()
	{
		var loaded = await ConfigFacade.LoadAndValidateAsync(TestConfigLocator.GetConfigDirectory());
		_configuration = loaded.Value;

		_services = new ServiceCollection()
			.AddLogging()
			.AddSingleton(_configuration)
			.AddRecipe()
			.AddPlc()
			.AddCsv()
			.AddClipboard()
			.AddSingleton<IS7Connection>(_s7Service)
			.AddSingleton<IS7Reader>(_s7Service)
			.AddSingleton<IS7ExecutionStream>(_s7Service)
			.AddSingleton<IPlcSyncService>(sp => BuildCoordinator(sp.GetRequiredService<RecipeMetadataRegistry>()))
			.AddSingleton<IPlcSyncOwnership, StubPlcSyncOwnership>()
			.BuildServiceProvider();

		_session = _services.GetRequiredService<RecipeSession>();
		_plc = _services.GetRequiredService<PlcLifecycleManager>();
		_session.Reset();
		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		_subscription = _plc.PlcState.Subscribe(snapshot => _statuses.Enqueue(snapshot.SyncStatus));
	}

	public async ValueTask DisposeAsync()
	{
		_subscription?.Dispose();
		_plc.Dispose();
		await _services.DisposeAsync();
	}

	[Fact]
	public async Task InSync_HoldsOnlyWhileThePlcConfirmedTheCurrentRecipe()
	{
		_plc.IsInSync.Should().BeFalse("sync is off");
		_s7Service.ManagingAreaToReturn = new PlcManagingAreaState(Committed: false, RecipeLines: 0);
		(await _plc.EnableSync(_configuration.PlcConfiguration)).IsSuccess.Should().BeTrue();
		_plc.IsInSync.Should().BeFalse("the comparison has not run");
		_s7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await WaitUntilAsync(() => _plc.IsInSync);

		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		_plc.IsInSync.Should().BeFalse("an edit ends it");
		await WaitUntilAsync(() => _plc.IsInSync);

		_s7Service.RaiseStateChanged(PlcConnectionState.Disconnected);
		_plc.IsInSync.Should().BeFalse("a link drop ends it");
	}

	[Fact]
	public async Task InSync_EndsWhileTheReconnectComparisonRuns_AndHoldsAgainAfterIt()
	{
		await ConnectInSyncAsync();
		_s7Service.RaiseStateChanged(PlcConnectionState.Disconnected);
		var comparisonGate = new ReadGate();
		_s7Service.ManagingAreaReadGate = comparisonGate;

		_s7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await comparisonGate.Entered.WaitAsync(TestToken);

		_plc.IsInSync.Should().BeFalse("the link is up and the recipe unchanged, but the comparison has not decided");
		comparisonGate.Release();
		await WaitUntilAsync(() => _plc.IsInSync);
	}

	[Fact]
	public async Task InSync_HoldsAfterATake()
	{
		_session.Reset().IsSuccess.Should().BeTrue();
		var plcRecipe = RecipeStubs.WithSteps(WaitActionId, 2);
		_s7Service.ManagingAreaToReturn = new PlcManagingAreaState(Committed: true, RecipeLines: 2);
		_s7Service.RecipeToReturn = plcRecipe;
		_plc.ReconnectRecipeAvailable += recipe => _plc.ApplyRecipeFromPlc(recipe, isAppFlowRunning: false);
		(await _plc.EnableSync(_configuration.PlcConfiguration)).IsSuccess.Should().BeTrue();

		_s7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await WaitUntilAsync(() => _session.Current.StepCount == plcRecipe.StepCount);

		_plc.IsInSync.Should().BeTrue();
		WriteCount.Should().Be(0);
	}

	[Fact]
	public async Task ReconnectTake_HeldBeforeTheUiRunsIt_KeepsThePause_ThenTakesInSync()
	{
		_session.Reset().IsSuccess.Should().BeTrue();
		var plcRecipe = RecipeStubs.WithSteps(WaitActionId, 2);
		_s7Service.ManagingAreaToReturn = new PlcManagingAreaState(Committed: true, RecipeLines: 2);
		_s7Service.RecipeToReturn = plcRecipe;
		var heldTakes = new ConcurrentQueue<Recipe>();
		_plc.ReconnectRecipeAvailable += heldTakes.Enqueue;
		(await _plc.EnableSync(_configuration.PlcConfiguration)).IsSuccess.Should().BeTrue();
		_s7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await WaitUntilAsync(() => !heldTakes.IsEmpty);
		await Task.Delay(_quietPeriod, TestToken);

		_plc.PlcSnapshot.IsWritePaused.Should().BeTrue("the take has not run");
		_plc.IsInSync.Should().BeFalse();
		WriteCount.Should().Be(0);

		_plc.ApplyRecipeFromPlc(heldTakes.Single(), isAppFlowRunning: false).Value.Should().BeTrue();

		_session.Current.StepCount.Should().Be(plcRecipe.StepCount);
		_plc.IsInSync.Should().BeTrue();
		await Task.Delay(_quietPeriod, TestToken);
		WriteCount.Should().Be(0, "the PLC already holds the taken recipe");
	}

	[Fact]
	public async Task InSync_HoldsAfterAConflictTake_WithNoWriteOfTheTakenRecipe()
	{
		var plcRecipe = RecipeStubs.WithSteps(WaitActionId, 2);
		_s7Service.ManagingAreaToReturn = new PlcManagingAreaState(Committed: true, RecipeLines: 2);
		_s7Service.RecipeToReturn = plcRecipe;
		var conflicts = new ConcurrentQueue<PlcRecipeConflict>();
		_plc.PlcRecipeConflictDetected += conflicts.Enqueue;
		(await _plc.EnableSync(_configuration.PlcConfiguration)).IsSuccess.Should().BeTrue();
		_s7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await WaitUntilAsync(() => !conflicts.IsEmpty);

		var take = _plc.TakeConflictRecipe(conflicts.Single().ComparisonId, _session.Current, Result.Ok(plcRecipe));

		take.Value.Should().Be(PlcTakeOutcome.Replaced);
		_plc.IsInSync.Should().BeTrue("the session notified sync of the taken recipe before the take ended the pause");
		await Task.Delay(_quietPeriod, TestToken);
		_plc.IsInSync.Should().BeTrue();
		WriteCount.Should().Be(0, "a notification of the taken recipe after the pause would start a write");
	}

	[Fact]
	public async Task SendNow_ReplacesAPendingDebounce_AndConfirmsTheCurrentRecipe()
	{
		await ConnectInSyncAsync();
		var writesBefore = WriteCount;
		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();

		var result = await _plc.SendRecipeNowAsync(TestToken).WaitAsync(_syncTimeout, TestToken);

		result.IsSuccess.Should().BeTrue();
		_plc.IsInSync.Should().BeTrue();
		await ShouldHoldTheScreenRecipeAsync();
		await Task.Delay(_quietPeriod, TestToken);
		WriteCount.Should().Be(writesBefore + 1, "the send replaced the debounced write");
	}

	[Fact]
	public async Task SendNow_BehindAWriteInFlight_SucceedsOnlyOnceTheCurrentRecipeIsWritten()
	{
		await ConnectInSyncAsync();
		var writeGate = new ReadGate();
		_transport.WriteGate = writeGate;
		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		await writeGate.Entered.WaitAsync(TestToken);
		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();

		var send = _plc.SendRecipeNowAsync(TestToken);
		await Task.Delay(100, TestToken);
		send.IsCompleted.Should().BeFalse("the write in flight holds an older recipe");
		writeGate.Release();
		var result = await send.WaitAsync(_syncTimeout, TestToken);

		result.IsSuccess.Should().BeTrue();
		_plc.IsInSync.Should().BeTrue();
		await ShouldHoldTheScreenRecipeAsync();
	}

	[Fact]
	public async Task SendNow_WithoutALink_FailsWithNotConnected_AndALaterSendWritesTheScreenRecipe()
	{
		await ConnectInSyncAsync();
		var writesBefore = WriteCount;
		_s7Service.IsConnected = false;
		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();

		var failed = await _plc.SendRecipeNowAsync(TestToken).WaitAsync(_syncTimeout, TestToken);
		_s7Service.IsConnected = true;
		var result = await _plc.SendRecipeNowAsync(TestToken).WaitAsync(_syncTimeout, TestToken);

		failed.Errors.Should().ContainSingle().Which.Should().BeOfType<NotConnectedError>();
		failed.Reasons.OfType<PlcRecipeMayBeIncomplete>().Should().BeEmpty("nothing reached the PLC");
		result.IsSuccess.Should().BeTrue("the dropped attempt left no recipe, so the send takes the screen recipe");
		WriteCount.Should().Be(writesBefore + 1);
		await ShouldHoldTheScreenRecipeAsync();
	}

	[Fact]
	public async Task SendNow_WhenTheLinkDropsDuringTheWrite_FailsWithTheLinkLoss()
	{
		await ConnectInSyncAsync();
		var writeGate = new ReadGate();
		_transport.WriteGate = writeGate;
		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		var send = _plc.SendRecipeNowAsync(TestToken);
		await writeGate.Entered.WaitAsync(TestToken);

		_s7Service.RaiseStateChanged(PlcConnectionState.Disconnected);
		var result = await send.WaitAsync(_syncTimeout, TestToken);
		writeGate.Release();

		result.HasError<ConnectionLostError>().Should().BeTrue();
		result.Reasons.OfType<PlcRecipeMayBeIncomplete>().Should().ContainSingle("the write had started");
		_plc.IsInSync.Should().BeFalse();
	}

	[Fact]
	public async Task SendNow_WhenTheWriteFailsWithAnEditQueued_FailsPromptly_AndSaysTheRecipeMayBeIncomplete()
	{
		await ConnectInSyncAsync();
		var writeGate = new ReadGate();
		_transport.WriteGate = writeGate;
		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		await writeGate.Entered.WaitAsync(TestToken);
		var send = _plc.SendRecipeNowAsync(TestToken);
		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		_transport.WriteFailure = new IOException("the PLC dropped the request");

		writeGate.Release();
		var result = await send.WaitAsync(_syncTimeout, TestToken);

		result.IsFailed.Should().BeTrue("the send ends with the write that failed, not with the edit queued behind it");
		result.Reasons.OfType<PlcRecipeMayBeIncomplete>().Should().ContainSingle();
	}

	[Fact]
	public async Task SendNow_WhenTheWriteEndsWithNothingNewerQueuedAndThePlcNotInSync_Fails()
	{
		await ConnectInSyncAsync();
		var writeGate = new ReadGate();
		_transport.WriteGate = writeGate;
		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		await writeGate.Entered.WaitAsync(TestToken);
		var send = _plc.SendRecipeNowAsync(TestToken);
		_session.AppendStep(ForLoopActionId).IsSuccess.Should().BeTrue();
		_session.IsValid.Should().BeFalse("an unclosed loop is a warning, so the edit is not written");

		writeGate.Release();
		var result = await send.WaitAsync(_syncTimeout, TestToken);

		result.Errors.Should().ContainSingle().Which.Should().BeOfType<WriteNotAllowedError>();
		result.Reasons.OfType<PlcRecipeMayBeIncomplete>().Should().BeEmpty("the write finished whole");
	}

	[Fact]
	public async Task SendNow_DoesNotWaitBehindAStaleWrite()
	{
		await ConnectInSyncAsync();
		var staleWriteGate = new ReadGate();
		_transport.WriteGate = staleWriteGate;
		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		await staleWriteGate.Entered.WaitAsync(TestToken);
		_s7Service.RaiseStateChanged(PlcConnectionState.Disconnected);
		_s7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await WaitUntilAsync(() => !_plc.PlcSnapshot.IsWritePaused);
		try
		{
			var result = await _plc.SendRecipeNowAsync(TestToken).WaitAsync(_syncTimeout, TestToken);

			result.IsSuccess.Should().BeTrue("the write the link drop made stale never counts");
			await ShouldHoldTheScreenRecipeAsync();
		}
		finally
		{
			staleWriteGate.Release();
		}
	}

	[Fact]
	public async Task SendNow_DuringAWritePause_IsRefusedWithoutTheIncompleteTag()
	{
		await ConnectInSyncAsync();
		_s7Service.RaiseStateChanged(PlcConnectionState.Disconnected);
		var comparisonGate = new ReadGate();
		_s7Service.ManagingAreaReadGate = comparisonGate;
		_s7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await comparisonGate.Entered.WaitAsync(TestToken);

		var result = await _plc.SendRecipeNowAsync(TestToken).WaitAsync(_syncTimeout, TestToken);
		comparisonGate.Release();

		result.Errors.Should().ContainSingle().Which.Should().BeOfType<WriteNotAllowedError>();
		result.Reasons.OfType<PlcRecipeMayBeIncomplete>().Should().BeEmpty();
	}

	[Fact]
	public async Task SendNow_DuringARun_IsParkedAndRefusedWithoutTheIncompleteTag()
	{
		await ConnectInSyncAsync();
		var execution = _configuration.PlcConfiguration.Layout.ExecutionDb;
		await _transport.WriteBytesAsync(execution.DbNumber, execution.RecipeActiveOffset, [1], TestToken);
		var writesBefore = WriteCount;
		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();

		var result = await _plc.SendRecipeNowAsync(TestToken).WaitAsync(_syncTimeout, TestToken);

		result.Errors.Should().ContainSingle().Which.Should().BeOfType<RecipeActiveError>();
		result.Reasons.OfType<PlcRecipeMayBeIncomplete>().Should().BeEmpty();
		WriteCount.Should().Be(writesBefore);
	}

	private async Task ConnectInSyncAsync()
	{
		_s7Service.ManagingAreaToReturn = new PlcManagingAreaState(Committed: false, RecipeLines: 0);
		(await _plc.EnableSync(_configuration.PlcConfiguration)).IsSuccess.Should().BeTrue();
		_s7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await WaitUntilAsync(() => _plc.IsInSync);
	}

	private async Task ShouldHoldTheScreenRecipeAsync()
	{
		var written = await _executor.ReadRecipeFromPlcAsync(TestToken);
		written.IsSuccess.Should().BeTrue();
		written.Value.Should().Be(_session.Current);
	}

	private static Task WaitUntilAsync(Func<bool> predicate)
	{
		return TestHelpers.WaitUntilAsync(predicate, _syncTimeout, _pollInterval, TestToken);
	}

	private PlcSyncCoordinator BuildCoordinator(RecipeMetadataRegistry registry)
	{
		var plcConfiguration = _configuration.PlcConfiguration;
		var layout = plcConfiguration.Layout;
		var arrayCodec = new ArrayCodec(layout.IntDb, layout.FloatDb, layout.StringDb, registry.GetStringMaxLength());
		_executor = new PlcTransactionExecutor(
			_transport,
			new RecipeConverter(registry),
			arrayCodec,
			plcConfiguration,
			NullLogger<PlcTransactionExecutor>.Instance);

		return new PlcSyncCoordinator(_executor, _s7Service, _s7Service, NullLoggerFactory.Instance);
	}
}
