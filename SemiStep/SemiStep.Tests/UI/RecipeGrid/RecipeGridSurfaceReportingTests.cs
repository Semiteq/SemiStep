using System.ComponentModel;

using Avalonia.Headless.XUnit;
using Avalonia.Threading;

using AwesomeAssertions;

using Microsoft.Extensions.Logging;

using SemiStep.Core.Plc.State;
using SemiStep.Tests.Core.Helpers;
using SemiStep.Tests.Helpers;
using SemiStep.Tests.UI.Helpers;

using SemiStep.UI.RecipeGrid;

using Xunit;

namespace SemiStep.Tests.UI.RecipeGrid;

[Trait("Component", "UI")]
[Trait("Area", "MessageReporting")]
[Trait("Category", "Unit")]
public sealed class RecipeGridSurfaceReportingTests : IAsyncLifetime
{
	private readonly UIFixture _fixture = new();
	private readonly RecordingLogger<CanonicalRecipeGridSurface> _logger = new();
	private readonly InvalidOperationException _failure = new("handler failed");
	private CanonicalRecipeGridSurface _surface = null!;

	public async ValueTask InitializeAsync()
	{
		await _fixture.InitializeAsync();
		new RecipeTestDriver(_fixture.Session).NewRecipe().AddFor(3).AddWait().AddEndFor();
		_surface = _fixture.CreateCanonicalSurface(_logger);
		_surface.Initialize();
	}

	public ValueTask DisposeAsync()
	{
		return _fixture.DisposeAsync();
	}

	[AvaloniaFact]
	public void ThrowInsideTheRunHighlight_IsReportedAndLogged()
	{
		ThrowOnRowChange(nameof(RecipeRowViewModel.IsCurrentStep));

		Push(line: 1, loopPass: 0);

		AssertReportedOnce();
	}

	[AvaloniaFact]
	public void ThrowInsideTheRunningStepFollow_IsReportedAndLogged()
	{
		using var poison = _surface.RunningStepScrollRequests.Subscribe(_ => throw _failure);

		Push(line: 1, loopPass: 0);

		AssertReportedOnce();
	}

	[AvaloniaFact]
	public void ThrowInsideTheLoopPassRefresh_IsReportedAndLogged()
	{
		ThrowOnRowChange(nameof(RecipeRowViewModel.LoopPassText));

		Push(line: 1, loopPass: 2);

		AssertReportedOnce();
	}

	private void ThrowOnRowChange(string propertyName)
	{
		foreach (var row in _surface.RecipeRows)
		{
			row.PropertyChanged += (_, e) => ThrowIfNamed(e, propertyName);
		}
	}

	private void ThrowIfNamed(PropertyChangedEventArgs e, string propertyName)
	{
		if (e.PropertyName == propertyName)
		{
			throw _failure;
		}
	}

	private void Push(int line, int loopPass)
	{
		_fixture.StubS7.PushExecutionState(PlcExecutionInfo.Empty with
		{
			RecipeActive = true,
			ActualLine = line,
			ForLoopCount1 = loopPass
		});
		Dispatcher.UIThread.RunJobs();
	}

	private void AssertReportedOnce()
	{
		_fixture.MessagePanel.Entries.Should().ContainSingle(entry => entry.IsError);
		_logger.Snapshot().Should().ContainSingle(entry => entry.Level == LogLevel.Error)
			.Which.Exception.Should().BeSameAs(_failure);
	}
}
