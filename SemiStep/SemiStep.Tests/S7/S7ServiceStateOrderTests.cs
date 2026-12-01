using System.Collections.Concurrent;

using AwesomeAssertions;

using SemiStep.Core.Plc.Configuration;
using SemiStep.Core.Plc.S7;
using SemiStep.Core.Plc.State;
using SemiStep.Tests.Helpers;
using SemiStep.Tests.S7.Helpers;

using Xunit;

namespace SemiStep.Tests.S7;

[Trait("Component", "S7")]
[Trait("Area", "ConnectionState")]
[Trait("Category", "Unit")]
public sealed class S7ServiceStateOrderTests
{
	private const int NeverMs = 100000;
	private const int IterationsPerWorker = 5000;

	private static readonly TimeSpan _hangGuard = TimeSpan.FromMinutes(2);

	private static readonly PlcConnectionState[] _expectedOrder =
	[
		PlcConnectionState.Connecting,
		PlcConnectionState.Connected,
		PlcConnectionState.Disconnected,
	];

	[Fact]
	public async Task LinkLossRightAfterConnect_SubscribersSeeStatesInChangeOrder()
	{
		var workerCount = Environment.ProcessorCount * 2;
		var failures = new ConcurrentQueue<string>();

		var workers = Enumerable.Range(0, workerCount)
			.Select(_ => Task.Run(() => RunIterationsAsync(failures), TestContext.Current.CancellationToken));
		await Task.WhenAll(workers).WaitAsync(_hangGuard, TestContext.Current.CancellationToken);

		failures.Count.Should().Be(0,
			"of {0} connect-then-loss runs, every subscriber must see Connecting, Connected, Disconnected "
			+ "and end on the service state; first failure: {1}",
			workerCount * IterationsPerWorker,
			failures.FirstOrDefault());
	}

	[Fact]
	public async Task SubscriberThrowingOnConnected_LeavesTheConnectAndThePollRunning()
	{
		var configuration = S7ServiceTests.BuildConfiguration(keepAliveIntervalMs: NeverMs, pollingIntervalMs: 50);
		var (service, driver) = S7ServiceTests.BuildService(configuration);
		var executionDbNumber = configuration.Layout.ExecutionDb.DbNumber;
		service.StateChanged += state =>
		{
			if (state == PlcConnectionState.Connected)
			{
				throw new InvalidOperationException("subscriber failed");
			}
		};

		await service.ConnectAsync(PlcConnectionSettings.Default);

		service.State.Should().Be(PlcConnectionState.Connected);
		await TestHelpers.WaitUntilAsync(
			() => driver.Calls.Any(call => call.DbNumber == executionDbNumber),
			cancellationToken: TestContext.Current.CancellationToken);

		await service.DisposeAsync();
	}

	private static async Task RunIterationsAsync(ConcurrentQueue<string> failures)
	{
		var configuration = S7ServiceTests.BuildConfiguration(keepAliveIntervalMs: NeverMs, pollingIntervalMs: NeverMs);
		for (var iteration = 0; iteration < IterationsPerWorker; iteration++)
		{
			var (service, driver) = S7ServiceTests.BuildService(configuration);
			var observed = new ConcurrentQueue<PlcConnectionState>();
			service.StateChanged += observed.Enqueue;

			var loss = Task.Run(() => LoseLinkOnceConnected(service, driver, observed));
			var connect = Task.Run(() => service.ConnectAsync(PlcConnectionSettings.Default));
			await Task.WhenAll(connect, loss);

			var serviceState = service.State;
			var observedOrder = observed.ToArray();
			if (!observedOrder.SequenceEqual(_expectedOrder) || observedOrder[^1] != serviceState)
			{
				failures.Enqueue($"observed [{string.Join(", ", observedOrder)}], service state {serviceState}");
			}

			await service.DisposeAsync();
		}
	}

	private static void LoseLinkOnceConnected(
		S7Service service,
		FakeS7Driver driver,
		ConcurrentQueue<PlcConnectionState> observed)
	{
		var spinWait = new SpinWait();
		while (service.State != PlcConnectionState.Connected)
		{
			spinWait.SpinOnce();
		}

		driver.PassRequestDeadline();
		while (!observed.Contains(PlcConnectionState.Disconnected))
		{
			spinWait.SpinOnce();
		}
	}
}
