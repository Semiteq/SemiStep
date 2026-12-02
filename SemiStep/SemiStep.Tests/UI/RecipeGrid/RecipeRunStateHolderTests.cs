using Avalonia.Headless.XUnit;
using Avalonia.Threading;

using AwesomeAssertions;

using SemiStep.Core.Plc.State;
using SemiStep.Tests.Core.Helpers;
using SemiStep.Tests.UI.Helpers;

using SemiStep.UI.RecipeGrid;

using Xunit;

namespace SemiStep.Tests.UI.RecipeGrid;

[Trait("Component", "UI")]
[Trait("Area", "ExecutionHighlight")]
[Trait("Category", "Unit")]
public sealed class RecipeRunStateHolderTests : IAsyncLifetime
{
	private const int StepCount = 6;

	private readonly UIFixture _fixture = new();
	private RecipeRunStateHolder _holder = null!;

	public async ValueTask InitializeAsync()
	{
		await _fixture.InitializeAsync();
		_fixture.SetSyncEnabled(true);
		_fixture.SeedRecipe(StepCount);
		_holder = _fixture.RunStateHolder;
	}

	public ValueTask DisposeAsync()
	{
		return _fixture.DisposeAsync();
	}

	[AvaloniaFact]
	public void RunStarts_SignalsOncePerRun()
	{
		var runStarts = 0;
		using var subscription = _holder.RunStarts.Subscribe(_ => runStarts++);

		Run(0, 1, 2);
		Stop();
		Run(0, 3);

		runStarts.Should().Be(2);
	}

	[AvaloniaFact]
	public void LinkLossDuringARun_KeepsTheRun_AndTheReconnectIsNoRunStart()
	{
		var runStarts = 0;
		using var subscription = _holder.RunStarts.Subscribe(_ => runStarts++);
		Run(2);

		_fixture.S7Service.IsConnected = false;
		Stop();
		var stateDuringTheLoss = _holder.State;
		_fixture.S7Service.IsConnected = true;
		Stop();
		Run(3);

		stateDuringTheLoss.RunningLine.Should().Be(2, "Empty on a link loss carries no reading");
		runStarts.Should().Be(1);
	}

	[AvaloniaFact]
	public void SyncOffDuringARun_KeepsTheRun_AndSyncOnAgainIsNoRunStart()
	{
		var runStarts = 0;
		using var subscription = _holder.RunStarts.Subscribe(_ => runStarts++);
		Run(2);

		_fixture.SetSyncEnabled(false);
		Stop();
		var stateDuringSyncOff = _holder.State;
		_fixture.SetSyncEnabled(true);
		Stop();
		Run(3);

		stateDuringSyncOff.RunningLine.Should().Be(2, "Empty on sync off carries no reading");
		runStarts.Should().Be(1);
	}

	[AvaloniaFact]
	public void LinkLossDuringARun_ThenAStopReadAfterTheReconnect_EndsTheRun()
	{
		Run(2);
		_fixture.S7Service.IsConnected = false;
		Stop();
		_fixture.S7Service.IsConnected = true;

		Push(PlcExecutionInfo.Empty with { ActualLine = 4 });

		_holder.State.Should().Be(RecipeRunState.Idle with { StopLine = 2, PastRowCount = 3 });
	}

	[AvaloniaFact]
	public void LateSubscriber_ReadsTheRunningState_AndSeesNoRunStart()
	{
		Run(2);
		var runStarts = 0;
		var states = new List<RecipeRunState>();

		using var runStartSubscription = _holder.RunStarts.Subscribe(_ => runStarts++);
		using var stateSubscription = _holder.States.Subscribe(states.Add);
		Run(3);

		runStarts.Should().Be(0);
		states.Select(state => state.RunningLine).Should().Equal(2, 3);
	}

	[AvaloniaFact]
	public void StopOnAStep_KeepsTheStopLineAndThePastRows()
	{
		Run(0, 1, 2);
		Stop();

		_holder.State.Should().Be(RecipeRunState.Idle with { StopLine = 2, PastRowCount = 3 });
	}

	[AvaloniaFact]
	public void InactiveEmissionPastTheLastStep_IsAFinishedRun()
	{
		Run(StepCount - 1);
		Push(PlcExecutionInfo.Empty with { ActualLine = StepCount });

		_holder.State.Should().Be(RecipeRunState.Idle with { IsFinished = true });
	}

	[AvaloniaFact]
	public async Task Save_KeepsTheStopLine()
	{
		Run(2);
		Stop();
		var path = Path.Combine(Path.GetTempPath(), $"semistep-run-state-holder-{Guid.NewGuid():N}.csv");
		try
		{
			(await _fixture.Coordinator.SaveRecipeAsync(path)).IsSuccess.Should().BeTrue();
			Dispatcher.UIThread.RunJobs();
		}
		finally
		{
			File.Delete(path);
		}

		_holder.State.StopLine.Should().Be(2);
	}

	[AvaloniaFact]
	public void EditWhileIdle_ClearsTheState_EditDuringARun_KeepsIt()
	{
		Run(2);
		_fixture.Coordinator.UpdateStepProperty(0, RecipeTestDriver.StepDurationColumn, "7").IsSuccess.Should().BeTrue();

		_holder.State.RunningLine.Should().Be(2);

		Stop();
		_fixture.Coordinator.UpdateStepProperty(0, RecipeTestDriver.StepDurationColumn, "8").IsSuccess.Should().BeTrue();

		_holder.State.Should().Be(RecipeRunState.Idle);
	}

	[AvaloniaFact]
	public void PollThatAdvancesOnlyTheStepTime_EmitsNoState()
	{
		Run(2);
		var states = new List<RecipeRunState>();
		using var subscription = _holder.States.Subscribe(states.Add);

		Push(PlcExecutionInfo.Empty with { RecipeActive = true, ActualLine = 2, StepCurrentTime = 3.5f });

		states.Should().ContainSingle("only the state current on subscription");
	}

	private void Run(params int[] lines)
	{
		foreach (var line in lines)
		{
			Push(PlcExecutionInfo.Empty with { RecipeActive = true, ActualLine = line });
		}
	}

	private void Stop()
	{
		Push(PlcExecutionInfo.Empty);
	}

	private void Push(PlcExecutionInfo info)
	{
		_fixture.S7Service.PushExecutionState(info);
		Dispatcher.UIThread.RunJobs();
	}
}
