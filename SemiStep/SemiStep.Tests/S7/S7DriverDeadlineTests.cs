using System.Diagnostics;

using AwesomeAssertions;

using SemiStep.Core.Plc.S7;
using SemiStep.Tests.Helpers;
using SemiStep.Tests.S7.Helpers;

using Xunit;

namespace SemiStep.Tests.S7;

[Trait("Component", "S7")]
[Trait("Area", "TransportDeadline")]
[Trait("Category", "Integration")]
public sealed class S7DriverDeadlineTests
{
	internal static readonly TimeSpan Deadline = TimeSpan.FromMilliseconds(300);
	internal static readonly TimeSpan DeadlineMargin = TimeSpan.FromSeconds(1.5);

	// Bounds every await, so a request without a deadline fails the test instead of hanging the run.
	internal static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(5);

	// At a PDU of 240 bytes S7netplus reads 222 and writes 205 bytes per request.
	private const int SmallPduSize = 240;
	private const int SmallPduReadChunk = 222;
	private const int SmallPduWriteChunk = 205;

	// A write request header alone fills this PDU, so a write chunk would hold zero bytes.
	private const int WriteHeaderOnlyPduSize = 35;
	private const int BlockStart = 10;
	private const int BlockLength = 600;

	// S7netplus closes the socket on cancellation; sweeping the cancel moment across a loopback round-trip lands
	// some cancels between its socket calls, where the library fails the read with a socket error.
	private const int CancelSweepAttempts = 1000;
	private const int CancelSweepMicroseconds = 300;

	[Fact]
	public async Task ConnectAsync_PlcNeverAnswers_FailsWithinDeadlineAndClosesClient()
	{
		await using var server = new LoopbackS7Server(LoopbackS7Behavior.NeverAnswer);
		await using var driver = new S7Driver(Deadline);
		var stopwatch = Stopwatch.StartNew();

		var connect = () => driver.ConnectAsync(server.Settings).WaitAsync(HangGuard, TestContext.Current.CancellationToken);

		await connect.Should().ThrowAsync<TimeoutException>().WithInnerException<TimeoutException, OperationCanceledException>();
		stopwatch.Elapsed.Should().BeLessThan(Deadline + DeadlineMargin);
		driver.IsConnected.Should().BeFalse();
		await WaitUntilAllClosedAsync(server);
	}

	[Fact]
	public async Task ReadBytesAsync_PlcNeverAnswers_FailsWithinDeadlineAndReleasesGate()
	{
		await using var server = new LoopbackS7Server(LoopbackS7Behavior.ConnectThenNeverAnswer);
		await using var driver = new S7Driver(Deadline);
		var deadlinePassedCount = 0;
		driver.RequestDeadlinePassed += () => Interlocked.Increment(ref deadlinePassedCount);
		await driver.ConnectAsync(server.Settings).WaitAsync(HangGuard, TestContext.Current.CancellationToken);
		var stopwatch = Stopwatch.StartNew();

		var read = () => driver.ReadBytesAsync(1, 0, 4).WaitAsync(HangGuard, TestContext.Current.CancellationToken);

		await read.Should().ThrowAsync<TimeoutException>().WithInnerException<TimeoutException, OperationCanceledException>();
		stopwatch.Elapsed.Should().BeLessThan(Deadline + DeadlineMargin);
		await AssertClientClosedAndGateFreeAsync(driver, server);
		deadlinePassedCount.Should().Be(1);
	}

	[Fact]
	public async Task WriteBytesAsync_PlcNeverAnswers_FailsWithinDeadlineAndReleasesGate()
	{
		await using var server = new LoopbackS7Server(LoopbackS7Behavior.ConnectThenNeverAnswer);
		await using var driver = new S7Driver(Deadline);
		var deadlinePassedCount = 0;
		driver.RequestDeadlinePassed += () => Interlocked.Increment(ref deadlinePassedCount);
		await driver.ConnectAsync(server.Settings).WaitAsync(HangGuard, TestContext.Current.CancellationToken);
		var stopwatch = Stopwatch.StartNew();

		var write = () => driver.WriteBytesAsync(1, 0, [1, 2]).WaitAsync(HangGuard, TestContext.Current.CancellationToken);

		await write.Should().ThrowAsync<TimeoutException>().WithInnerException<TimeoutException, OperationCanceledException>();
		stopwatch.Elapsed.Should().BeLessThan(Deadline + DeadlineMargin);
		await AssertClientClosedAndGateFreeAsync(driver, server);
		deadlinePassedCount.Should().Be(1);
	}

	[Fact]
	public async Task ConnectAsync_Repeated_ClosesEachPreviousClient()
	{
		await using var server = new LoopbackS7Server(LoopbackS7Behavior.ConnectThenNeverAnswer);
		await using var driver = new S7Driver(Deadline);

		for (var attempt = 0; attempt < 3; attempt++)
		{
			await driver.ConnectAsync(server.Settings).WaitAsync(HangGuard, TestContext.Current.CancellationToken);
		}

		await TestHelpers.WaitUntilAsync(
			() => server.AcceptedCount == 3 && server.OpenCount == 1,
			cancellationToken: TestContext.Current.CancellationToken);
		driver.IsConnected.Should().BeTrue();
	}

	[Fact]
	public async Task ConnectAsync_RepeatedPastDeadline_LeavesNoClientOpen()
	{
		await using var server = new LoopbackS7Server(LoopbackS7Behavior.NeverAnswer);
		await using var driver = new S7Driver(Deadline);

		for (var attempt = 0; attempt < 3; attempt++)
		{
			var connect = () => driver.ConnectAsync(server.Settings).WaitAsync(HangGuard, TestContext.Current.CancellationToken);
			await connect.Should().ThrowAsync<TimeoutException>().WithInnerException<TimeoutException, OperationCanceledException>();
		}

		server.AcceptedCount.Should().Be(3);
		await WaitUntilAllClosedAsync(server);
	}

	[Fact]
	public async Task ReadBytesAsync_CallerCancels_RaisesNoDeadlinePassed()
	{
		await using var server = new LoopbackS7Server(LoopbackS7Behavior.ConnectThenNeverAnswer);
		await using var driver = new S7Driver(HangGuard);
		var deadlinePassedCount = 0;
		driver.RequestDeadlinePassed += () => Interlocked.Increment(ref deadlinePassedCount);
		await driver.ConnectAsync(server.Settings).WaitAsync(HangGuard, TestContext.Current.CancellationToken);
		using var callerCancel = new CancellationTokenSource(Deadline);

		var read = () => driver.ReadBytesAsync(1, 0, 4, callerCancel.Token)
			.WaitAsync(HangGuard, TestContext.Current.CancellationToken);

		await read.Should().ThrowAsync<OperationCanceledException>();
		deadlinePassedCount.Should().Be(0);
	}

	[Fact]
	public async Task ReadBytesAsync_CallerCancelsAtAnyPointOfAnAnsweredRequest_ThrowsOnlyCancellation()
	{
		await using var server = new LoopbackS7Server(LoopbackS7Behavior.Answer);
		await using var driver = new S7Driver(HangGuard);
		var otherFailures = new List<Exception>();

		for (var attempt = 0; attempt < CancelSweepAttempts; attempt++)
		{
			if (!driver.IsConnected)
			{
				await driver.ConnectAsync(server.Settings).WaitAsync(HangGuard, TestContext.Current.CancellationToken);
			}

			using var callerCancel = new CancellationTokenSource();
			var read = driver.ReadBytesAsync(1, 0, 22, callerCancel.Token);
			SpinFor(TimeSpan.FromMicroseconds(attempt % CancelSweepMicroseconds));
			callerCancel.Cancel();
			try
			{
				await read.WaitAsync(HangGuard, TestContext.Current.CancellationToken);
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				otherFailures.Add(ex);
			}
			catch (OperationCanceledException)
			{
			}
		}

		otherFailures.Should().BeEmpty("a cancelled request is a cancellation, not a PLC failure");
	}

	[Fact]
	public async Task BlockTransfers_LongerThanDeadline_ArmAFreshDeadlinePerPdu()
	{
		var chunkDelay = TimeSpan.FromMilliseconds(500);
		var deadline = TimeSpan.FromSeconds(1);
		await using var server = new LoopbackS7Server(LoopbackS7Behavior.Answer, chunkDelay, pduSize: SmallPduSize);
		await using var driver = new S7Driver(deadline);
		await driver.ConnectAsync(server.Settings).WaitAsync(HangGuard, TestContext.Current.CancellationToken);
		var written = Enumerable.Range(0, BlockLength).Select(index => (byte)(index % 251)).ToArray();
		var stopwatch = Stopwatch.StartNew();

		await driver.WriteBytesAsync(1, BlockStart, written, TestContext.Current.CancellationToken).WaitAsync(HangGuard, TestContext.Current.CancellationToken);
		var read = await driver.ReadBytesAsync(1, BlockStart, BlockLength, TestContext.Current.CancellationToken)
			.WaitAsync(HangGuard, TestContext.Current.CancellationToken);

		read.Should().Equal(written);
		server.RequestCount.Should().Be(6, "a 600-byte block is three write PDUs and three read PDUs at a PDU of 240");
		stopwatch.Elapsed.Should().BeGreaterThan(2 * deadline, "each block alone takes longer than one deadline");
	}

	[Fact]
	public async Task BlockTransfers_ExactMultipleOfChunk_SendNoEmptyTrailingRequest()
	{
		await using var server = new LoopbackS7Server(LoopbackS7Behavior.Answer, pduSize: SmallPduSize);
		await using var driver = new S7Driver(Deadline);
		await driver.ConnectAsync(server.Settings).WaitAsync(HangGuard, TestContext.Current.CancellationToken);
		var written = Enumerable.Range(0, 2 * SmallPduWriteChunk).Select(index => (byte)(index % 251)).ToArray();

		await driver.WriteBytesAsync(1, BlockStart, written, TestContext.Current.CancellationToken)
			.WaitAsync(HangGuard, TestContext.Current.CancellationToken);
		var read = await driver.ReadBytesAsync(1, BlockStart, 2 * SmallPduReadChunk, TestContext.Current.CancellationToken)
			.WaitAsync(HangGuard, TestContext.Current.CancellationToken);

		read.Take(written.Length).Should().Equal(written);
		server.RequestCount.Should().Be(4, "two full write chunks and two full read chunks");
	}

	[Fact]
	public async Task WriteBytesAsync_PduSmallerThanRequestHeader_ThrowsAndReleasesGate()
	{
		await using var server = new LoopbackS7Server(LoopbackS7Behavior.Answer, pduSize: WriteHeaderOnlyPduSize);
		await using var driver = new S7Driver(Deadline);
		await driver.ConnectAsync(server.Settings).WaitAsync(HangGuard, TestContext.Current.CancellationToken);

		// A zero-byte chunk would loop without yielding; Task.Run keeps that loop off the test thread for HangGuard.
		var write = () => Task.Run(() => driver.WriteBytesAsync(1, 0, [1, 2]), TestContext.Current.CancellationToken)
			.WaitAsync(HangGuard, TestContext.Current.CancellationToken);

		await write.Should().ThrowAsync<InvalidOperationException>();
		var read = await driver.ReadBytesAsync(1, 0, 4, TestContext.Current.CancellationToken)
			.WaitAsync(HangGuard, TestContext.Current.CancellationToken);
		read.Should().HaveCount(4, "a read header still fits, and the failed write left the transport gate free");
	}

	private static async Task AssertClientClosedAndGateFreeAsync(S7Driver driver, LoopbackS7Server server)
	{
		driver.IsConnected.Should().BeFalse();
		await WaitUntilAllClosedAsync(server);

		var nextRead = () => driver.ReadBytesAsync(1, 0, 4).WaitAsync(HangGuard, TestContext.Current.CancellationToken);
		var stopwatch = Stopwatch.StartNew();
		await nextRead.Should().ThrowAsync<DriverNotConnectedException>();
		stopwatch.Elapsed.Should().BeLessThan(DeadlineMargin, "the next request enters the transport gate at once");
	}

	private static void SpinFor(TimeSpan duration)
	{
		var stopwatch = Stopwatch.StartNew();
		while (stopwatch.Elapsed < duration)
		{
			Thread.SpinWait(1);
		}
	}

	private static Task WaitUntilAllClosedAsync(LoopbackS7Server server)
	{
		return TestHelpers.WaitUntilAsync(
			() => server.AcceptedCount > 0 && server.OpenCount == 0,
			cancellationToken: TestContext.Current.CancellationToken);
	}
}
