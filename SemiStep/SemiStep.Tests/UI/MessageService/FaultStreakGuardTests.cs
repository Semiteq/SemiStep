using Avalonia.Headless.XUnit;

using AwesomeAssertions;

using Microsoft.Extensions.Logging;

using SemiStep.Tests.Helpers;

using SemiStep.UI.Localization;
using SemiStep.UI.MessageService;

using Xunit;

namespace SemiStep.Tests.UI.MessageService;

[Trait("Component", "UI")]
[Trait("Area", "MessageReporting")]
[Trait("Category", "Unit")]
public sealed class FaultStreakGuardTests : IDisposable
{
	private readonly MessagePanelViewModel _panel = new();
	private readonly RecordingLogger<FaultStreakGuardTests> _logger = new();
	private readonly FaultStreakGuard _guard;

	public FaultStreakGuardTests()
	{
		_guard = new FaultStreakGuard(_panel, _logger, new LocalizedText(nameof(Resources.ExecutionStateUpdateFailed)));
	}

	public void Dispose()
	{
		_panel.Dispose();
	}

	[AvaloniaFact]
	public void RepeatedThrows_ReportAndLogOnlyTheFirstOfTheStreak()
	{
		var failure = new InvalidOperationException("poll failed");

		_guard.Run(() => throw failure);
		_panel.ClearOperation();
		_guard.Run(() => throw failure);
		_guard.Run(() => throw failure);

		_panel.Entries.Should().NotContain(entry => entry.IsError, "a repeat of the streak does not report again");
		_logger.Snapshot().Should().ContainSingle(entry => entry.Level == LogLevel.Error)
			.Which.Exception.Should().BeSameAs(failure);
	}

	[AvaloniaFact]
	public void ThrowAfterASuccess_StartsANewStreakAndReportsAgain()
	{
		_guard.Run(() => throw new InvalidOperationException("first streak"));
		_panel.ClearOperation();
		_guard.Run(() => { });

		_guard.Run(() => throw new InvalidOperationException("second streak"));

		_panel.Entries.Should().ContainSingle(entry => entry.IsError);
		_logger.Snapshot().Where(entry => entry.Level == LogLevel.Error).Should().HaveCount(2);
	}
}
