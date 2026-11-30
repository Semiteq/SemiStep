using AwesomeAssertions;

using FluentResults;

using SemiStep.Core.Plc;
using SemiStep.Core.Recipes;

using Xunit;

namespace SemiStep.Tests.Domain;

/// <summary>A posted turn-off is checked again when it runs; these are the cases that skip it.</summary>
[Trait("Component", "Domain")]
[Trait("Area", "WritePause")]
[Trait("Category", "Unit")]
public sealed class PlcComparisonStateTests
{
	private readonly PlcComparisonState _state = new();

	[Fact]
	public void FailureCapTurnOff_IsSkipped_WhenALaterComparisonDecided()
	{
		var turnOff = ReachTheFailureCap();
		var comparisonId = BeginComparison();

		lock (_state.Gate)
		{
			_state.TryDecideLocked(comparisonId).Should().BeTrue();
		}

		_state.IsDue(turnOff).Should().BeFalse("the decision reset the failures the turn-off counted");
	}

	[Fact]
	public void FailureCapTurnOff_IsDue_WhileItsFailuresStand()
	{
		var turnOff = ReachTheFailureCap();

		_state.IsDue(turnOff).Should().BeTrue();
	}

	[Fact]
	public void TurnOff_FromAnOlderSyncOnPeriod_IsSkipped()
	{
		TurnOn();
		SyncTurnOff turnOff;
		lock (_state.Gate)
		{
			turnOff = _state.TurnOffLocked(new Error("conflict not answered"));
		}

		_state.TurnOff(() => { });
		TurnOn();

		_state.IsDue(turnOff).Should().BeFalse("sync was turned off and on since the turn-off was posted");
	}

	[Fact]
	public void TurnOff_AfterSyncWentOff_IsSkipped()
	{
		TurnOn();
		SyncTurnOff turnOff;
		lock (_state.Gate)
		{
			turnOff = _state.TurnOffLocked(new Error("conflict not answered"));
		}

		_state.TurnOff(() => { });

		_state.IsDue(turnOff).Should().BeFalse();
	}

	[Fact]
	public void Comparison_DoesNotStart_WhileSyncIsOff()
	{
		_state.TryBeginComparison(isFromConnectedEvent: true).Should().BeNull();

		TurnOn();
		_state.TurnOff(() => { });

		_state.TryBeginComparison(isFromConnectedEvent: false).Should().BeNull();
	}

	[Fact]
	public void StaleOffer_IsNotTaken_AndDoesNotClearTheCurrentOne()
	{
		TurnOn();
		var staleId = BeginComparison();
		var currentId = BeginComparison();
		var currentOffer = new PlcRecipeOffer(currentId, Recipe.Empty, IsConflict: true);

		lock (_state.Gate)
		{
			_state.OfferLocked(currentOffer);
			_state.TakeOfferLocked(offer => offer.ComparisonId == staleId).Should().BeNull();
			_state.TakeOfferLocked(offer => offer.ComparisonId == currentId).Should().Be(currentOffer);
		}
	}

	private SyncTurnOff ReachTheFailureCap()
	{
		TurnOn();
		SyncTurnOff? turnOff = null;
		for (var failure = 0; failure < PlcComparisonState.FailedComparisonLimit; failure++)
		{
			_state.TryFail(BeginComparison(), out turnOff).Should().BeTrue();
		}

		return turnOff ?? throw new InvalidOperationException("The last allowed failure posts no turn-off");
	}

	private void TurnOn()
	{
		_state.TurnOn(() => { });
		_state.EndEnabling();
	}

	private long BeginComparison()
	{
		return _state.TryBeginComparison(isFromConnectedEvent: false)
			?? throw new InvalidOperationException("Sync is off");
	}
}
