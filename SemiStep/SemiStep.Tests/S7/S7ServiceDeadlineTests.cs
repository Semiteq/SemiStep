using System.Diagnostics;

using AwesomeAssertions;

using SemiStep.Core.Plc.S7;
using SemiStep.Core.Plc.State;
using SemiStep.Core.Plc.Sync;
using SemiStep.Core.Recipes;
using SemiStep.Tests.Helpers;
using SemiStep.Tests.S7.Helpers;

using Xunit;

namespace SemiStep.Tests.S7;

[Trait("Component", "S7")]
[Trait("Area", "TransportDeadline")]
[Trait("Category", "Integration")]
public sealed class S7ServiceDeadlineTests
{
	private const int NeverMs = 100000;

	private static readonly TimeSpan _deadline = S7DriverDeadlineTests.Deadline;
	private static readonly TimeSpan _deadlineMargin = S7DriverDeadlineTests.DeadlineMargin;
	private static readonly TimeSpan _hangGuard = S7DriverDeadlineTests.HangGuard;

	[Fact]
	public async Task ReadPastDeadline_FailsAndDeclaresLinkLoss_ThenReconnects()
	{
		await using var server = new LoopbackS7Server(LoopbackS7Behavior.ConnectThenNeverAnswer);
		await using var driver = new S7Driver(_deadline);
		var configuration = S7ServiceTests.BuildConfiguration(keepAliveIntervalMs: NeverMs, pollingIntervalMs: NeverMs);
		await using var service = S7ServiceTests.BuildService(configuration, driver).Service;
		await service.ConnectAsync(server.Settings).WaitAsync(_hangGuard, TestContext.Current.CancellationToken);
		var stopwatch = Stopwatch.StartNew();

		var result = await service.ReadRecipeFromPlcAsync(TestContext.Current.CancellationToken)
			.WaitAsync(_hangGuard, TestContext.Current.CancellationToken);

		stopwatch.Elapsed.Should().BeLessThan(_deadline + _deadlineMargin);
		result.HasError<PlcCommandFailedError>().Should().BeTrue();
		await TestHelpers.WaitUntilAsync(
			() => service.State == PlcConnectionState.Disconnected,
			cancellationToken: TestContext.Current.CancellationToken);
		await TestHelpers.WaitUntilAsync(
			() => server.AcceptedCount >= 2,
			timeout: TimeSpan.FromSeconds(4),
			pollInterval: TestHelpers.DefaultPollInterval,
			cancellationToken: TestContext.Current.CancellationToken);
	}

	[Fact]
	public async Task PollPastDeadline_ReconnectsWithoutWaitingForThePollToStop()
	{
		await using var server = new LoopbackS7Server(LoopbackS7Behavior.ConnectThenNeverAnswer);
		await using var driver = new S7Driver(_deadline);
		var configuration = S7ServiceTests.BuildConfiguration(keepAliveIntervalMs: NeverMs, pollingIntervalMs: 50);
		await using var service = S7ServiceTests.BuildService(configuration, driver).Service;

		await service.ConnectAsync(server.Settings).WaitAsync(_hangGuard, TestContext.Current.CancellationToken);

		// Deadline, the 1 s first reconnect delay and a margin; the 5 s poll stop timeout does not fit.
		await TestHelpers.WaitUntilAsync(
			() => server.AcceptedCount >= 2,
			timeout: _deadline + TimeSpan.FromSeconds(1) + _deadlineMargin,
			pollInterval: TestHelpers.DefaultPollInterval,
			cancellationToken: TestContext.Current.CancellationToken);
	}

	[Fact]
	public async Task RecipeWritePastDeadline_IsAFailedWrite()
	{
		await using var server = new LoopbackS7Server(LoopbackS7Behavior.ConnectThenNeverAnswer);
		await using var driver = new S7Driver(_deadline);
		var configuration = S7ServiceTests.BuildConfiguration(keepAliveIntervalMs: NeverMs, pollingIntervalMs: NeverMs);
		var (builtService, executor) = S7ServiceTests.BuildService(configuration, driver);
		await using var service = builtService;
		await service.ConnectAsync(server.Settings).WaitAsync(_hangGuard, TestContext.Current.CancellationToken);
		var stopwatch = Stopwatch.StartNew();

		var result = await executor.WriteRecipeWithRetryAsync(Recipe.Empty, TestContext.Current.CancellationToken)
			.WaitAsync(_hangGuard, TestContext.Current.CancellationToken);

		stopwatch.Elapsed.Should().BeLessThan(_deadline + _deadlineMargin);
		result.HasError<PlcCommandFailedError>().Should().BeTrue();
	}
}
