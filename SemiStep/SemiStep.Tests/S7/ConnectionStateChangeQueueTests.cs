using System.Collections.Concurrent;

using AwesomeAssertions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using SemiStep.Core.Plc.S7;
using SemiStep.Core.Plc.State;
using SemiStep.Tests.Helpers;

using Xunit;

namespace SemiStep.Tests.S7;

[Trait("Component", "S7")]
[Trait("Area", "ConnectionState")]
[Trait("Category", "Unit")]
public sealed class ConnectionStateChangeQueueTests
{
	private static readonly TimeSpan _hangGuard = TimeSpan.FromSeconds(10);

	[Fact]
	public async Task ChangesQueuedWhileASubscriberBlocks_ArriveAfterIt_InQueueOrder()
	{
		var queue = new ConnectionStateChangeQueue(NullLogger.Instance);
		var observed = new ConcurrentQueue<PlcConnectionState>();
		using var release = new ManualResetEventSlim();
		var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		void Subscriber(PlcConnectionState state)
		{
			if (state == PlcConnectionState.Connecting && blocked.TrySetResult())
			{
				release.Wait(_hangGuard);
			}

			observed.Enqueue(state);
		}

		queue.Enqueue(PlcConnectionState.Connecting, Subscriber);
		var delivery = Task.Run(queue.Deliver, TestContext.Current.CancellationToken);
		await blocked.Task.WaitAsync(_hangGuard, TestContext.Current.CancellationToken);

		queue.Enqueue(PlcConnectionState.Connected, Subscriber);
		queue.Deliver();
		queue.Enqueue(PlcConnectionState.Disconnected, Subscriber);
		queue.Deliver();

		observed.Should().BeEmpty("a raise during a delivery returns at once and leaves its change to that delivery");
		release.Set();
		await delivery.WaitAsync(_hangGuard, TestContext.Current.CancellationToken);
		observed.Should().Equal(
			PlcConnectionState.Connecting,
			PlcConnectionState.Connected,
			PlcConnectionState.Disconnected);
	}

	[Fact]
	public void ThrowingSubscriber_IsLogged_AndTheOtherSubscribersAndLaterChangesStillArrive()
	{
		var logger = new RecordingLogger<S7Service>();
		var queue = new ConnectionStateChangeQueue(logger);
		var observed = new List<PlcConnectionState>();
		Action<PlcConnectionState> subscribers = _ => throw new InvalidOperationException("subscriber failed");
		subscribers += observed.Add;
		queue.Enqueue(PlcConnectionState.Connected, subscribers);
		queue.Enqueue(PlcConnectionState.Disconnected, subscribers);

		var deliver = queue.Deliver;

		deliver.Should().NotThrow();
		observed.Should().Equal(PlcConnectionState.Connected, PlcConnectionState.Disconnected);
		logger.Snapshot().Should().HaveCount(2)
			.And.OnlyContain(entry => entry.Level == LogLevel.Error && entry.Exception is InvalidOperationException);
	}
}
