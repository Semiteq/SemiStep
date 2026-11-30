using System.Collections.Concurrent;

using AwesomeAssertions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using SemiStep.Core.Configuration;
using SemiStep.Core.Configuration.Facade;
using SemiStep.Core.Plc;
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

/// <summary>
/// The #181 race end to end, with the real sync coordinator: nothing reaches the PLC between sync on or a link drop
/// and the comparison that decides.
/// </summary>
[Trait("Component", "Domain")]
[Trait("Area", "WritePause")]
[Trait("Category", "Integration")]
public sealed class PlcWritePauseSyncTests : IAsyncLifetime
{
	private const int WaitActionId = 10;

	private static readonly TimeSpan _syncTimeout = TimeSpan.FromSeconds(5);
	private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(20);

	// Past the 1 s debounce, so a write the pause failed to hold would have started.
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

	public async ValueTask InitializeAsync()
	{
		var loaded = await ConfigFacade.LoadAndValidateAsync(TestConfigLocator.GetConfigDirectory());
		_configuration = loaded.Value;

		_services = new ServiceCollection()
			.AddLogging()
			.AddSingleton(_configuration)
			.AddRecipe()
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
		_plc.Initialize();
		_session.Reset();
		_subscription = _plc.PlcState.Subscribe(snapshot => _statuses.Enqueue(snapshot.SyncStatus));
	}

	public async ValueTask DisposeAsync()
	{
		_subscription?.Dispose();
		_plc.Dispose();
		await _services.DisposeAsync();
	}

	[Fact]
	public async Task EditDuringTheConnect_WritesNothingBeforeTheComparison()
	{
		_s7Service.ManagingAreaToReturn = new PlcManagingAreaState(Committed: false, RecipeLines: 0);
		_s7Service.RaiseConnectedDuringConnect = true;
		var connectGate = new ReadGate();
		_s7Service.ConnectGate = connectGate;
		var comparisonGate = new ReadGate();
		_s7Service.ManagingAreaReadGate = comparisonGate;

		var enable = _plc.EnableSync(_configuration.PlcConfiguration);
		await connectGate.Entered.WaitAsync(TestToken);
		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		await Task.Delay(_quietPeriod, TestToken);
		connectGate.Release();
		(await enable).IsSuccess.Should().BeTrue();
		await comparisonGate.Entered.WaitAsync(TestToken);
		await Task.Delay(_quietPeriod, TestToken);

		_statuses.Should().NotContain(PlcSyncStatus.Syncing, "the comparison has not decided yet");

		comparisonGate.Release();
		await WaitForPlcToHoldTheScreenRecipeAsync();
	}

	[Fact]
	public async Task ReconnectInsideTheDebounce_WritesNothingBeforeTheComparison()
	{
		_s7Service.ManagingAreaToReturn = new PlcManagingAreaState(Committed: false, RecipeLines: 0);
		(await _plc.EnableSync(_configuration.PlcConfiguration)).IsSuccess.Should().BeTrue();
		_s7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await WaitForPlcToHoldTheScreenRecipeAsync();
		var writesBefore = _statuses.Count(status => status == PlcSyncStatus.Syncing);

		_s7Service.RaiseStateChanged(PlcConnectionState.Disconnected);
		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		var comparisonGate = new ReadGate();
		_s7Service.ManagingAreaReadGate = comparisonGate;
		_s7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await comparisonGate.Entered.WaitAsync(TestToken);
		await Task.Delay(_quietPeriod, TestToken);

		_statuses.Count(status => status == PlcSyncStatus.Syncing).Should().Be(writesBefore,
			"the edit made during the outage waits for the comparison of the reconnect");

		comparisonGate.Release();
		await WaitForPlcToHoldTheScreenRecipeAsync(writesBefore);
	}

	[Fact]
	public async Task NewDuringThePause_IsNotWritten_AndThePlcRecipeReplacesIt()
	{
		_session.AppendStep(WaitActionId).IsSuccess.Should().BeTrue();
		var plcRecipe = RecipeStubs.WithSteps(WaitActionId, 2);
		_s7Service.ManagingAreaToReturn = new PlcManagingAreaState(Committed: true, RecipeLines: 2);
		_s7Service.RecipeToReturn = plcRecipe;
		_plc.RegisterReconnectApplyCallback(recipe =>
			Task.FromResult(_plc.ApplyRecipeFromPlc(recipe, isAppFlowRunning: false).ToResult()));
		(await _plc.EnableSync(_configuration.PlcConfiguration)).IsSuccess.Should().BeTrue();
		var comparisonGate = new ReadGate();
		_s7Service.ManagingAreaReadGate = comparisonGate;
		_s7Service.RaiseStateChanged(PlcConnectionState.Connected);
		await comparisonGate.Entered.WaitAsync(TestToken);

		_session.Reset().IsSuccess.Should().BeTrue();
		await Task.Delay(_quietPeriod, TestToken);
		comparisonGate.Release();
		await TestHelpers.WaitUntilAsync(
			() => _session.Current.StepCount == plcRecipe.StepCount,
			_syncTimeout,
			_pollInterval,
			TestToken);
		await Task.Delay(_quietPeriod, TestToken);

		_statuses.Should().NotContain(PlcSyncStatus.Syncing, "neither the new recipe nor the taken one is written");
	}

	private async Task WaitForPlcToHoldTheScreenRecipeAsync(int writesBefore = 0)
	{
		await TestHelpers.WaitUntilAsync(
			() => _statuses.Count(status => status == PlcSyncStatus.Syncing) > writesBefore
				&& _plc.SyncStatus == PlcSyncStatus.Synced,
			_syncTimeout,
			_pollInterval,
			TestToken);

		var written = await _executor.ReadRecipeFromPlcAsync(TestToken);
		written.IsSuccess.Should().BeTrue();
		written.Value.Should().Be(_session.Current, "the pause ends with a write of the newest screen recipe");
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
