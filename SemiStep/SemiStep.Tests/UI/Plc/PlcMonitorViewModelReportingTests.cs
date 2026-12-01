using System.Reactive.Concurrency;
using System.Reactive.Linq;

using Avalonia.Headless.XUnit;
using Avalonia.Threading;

using AwesomeAssertions;

using Microsoft.Extensions.Logging;

using ReactiveUI;

using SemiStep.Core.Plc.State;

using SemiStep.Tests.Helpers;
using SemiStep.Tests.UI.Helpers;

using SemiStep.UI.Plc;

using Xunit;

namespace SemiStep.Tests.UI.Plc;

[Trait("Component", "UI")]
[Trait("Area", "MessageReporting")]
[Trait("Category", "Unit")]
public sealed class PlcMonitorViewModelReportingTests : IAsyncLifetime
{
	private readonly UIFixture _fixture = new();
	private readonly RecordingLogger<PlcMonitorViewModel> _logger = new();

	public ValueTask InitializeAsync()
	{
		return _fixture.InitializeAsync();
	}

	public ValueTask DisposeAsync()
	{
		return _fixture.DisposeAsync();
	}

	[AvaloniaFact]
	public void ExecutionStateError_ReportsOnceToPanelAndLogsTheException()
	{
		var failure = new InvalidOperationException("execution stream failed");
		using var monitor = new PlcMonitorViewModel(
			_fixture.Coordinator,
			_fixture.PlcUiAdapter,
			_fixture.RecipeMetadataRegistry,
			_fixture.MessagePanel,
			new HistoricalScheduler(),
			_logger);

		var act = () =>
		{
			_fixture.StubS7.FailExecutionState(failure);
			Dispatcher.UIThread.RunJobs();
		};

		act.Should().NotThrow("a stream error must reach the panel, not the dispatcher");
		_fixture.MessagePanel.Entries.Should().ContainSingle(entry => entry.IsError);
		var logged = _logger.Snapshot().Should().ContainSingle().Subject;
		logged.Level.Should().Be(LogLevel.Error);
		logged.Exception.Should().BeSameAs(failure);
	}

	[AvaloniaFact]
	public void ThrowInsideTheExecutionStateHandler_ReportsOncePerStreakAndKeepsTheSubscription()
	{
		var failure = new InvalidOperationException("handler failed");
		using var monitor = new PlcMonitorViewModel(
			_fixture.Coordinator,
			_fixture.PlcUiAdapter,
			_fixture.RecipeMetadataRegistry,
			_fixture.MessagePanel,
			new HistoricalScheduler(),
			_logger);
		var poison = monitor.WhenAnyValue(x => x.ActualLine)
			.Skip(1)
			.Subscribe(_ => throw failure);

		PushLine(1);
		_fixture.MessagePanel.ClearOperation();
		PushLine(2);
		poison.Dispose();
		PushLine(3);

		_fixture.MessagePanel.Entries.Should().NotContain(entry => entry.IsError, "the repeat inside the streak stays silent");
		_logger.Snapshot().Should().ContainSingle(entry => entry.Level == LogLevel.Error)
			.Which.Exception.Should().BeSameAs(failure);
		monitor.ActualLine.Should().Be(3, "the subscription survives the throws");
	}

	private void PushLine(int line)
	{
		_fixture.StubS7.PushExecutionState(PlcExecutionInfo.Empty with { RecipeActive = true, ActualLine = line });
		Dispatcher.UIThread.RunJobs();
	}
}
