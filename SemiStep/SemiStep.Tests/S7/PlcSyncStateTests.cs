using AwesomeAssertions;

using Microsoft.Extensions.Logging.Abstractions;

using SemiStep.Core.Plc.Sync;
using SemiStep.Core.Recipes;

using Xunit;

namespace SemiStep.Tests.S7;

[Trait("Component", "S7")]
[Trait("Area", "SendNow")]
[Trait("Category", "Unit")]
public sealed class PlcSyncStateTests
{
	[Fact]
	public async Task DroppedSendNow_IsNotAnswered_AndTheNextSendNowGetsItsOwnAnswer()
	{
		var state = new PlcSyncState(_ => Task.CompletedTask, NullLogger<PlcSyncCoordinator>.Instance);
		state.SetSyncEnabled(true);
		state.EndWritePauseInSync();
		state.NotifyValidRecipe(Recipe.Empty);
		var dropped = state.RequestSendNow(Recipe.Empty).Request!;

		state.DropSendNow(dropped);
		var next = state.RequestSendNow(Recipe.Empty).Request!;
		state.ResetForDisable();

		dropped.IsCompleted.Should().BeFalse("a cancelled wait leaves the slot to the next request");
		next.IsCompleted.Should().BeTrue("a reset answers the waiting request");
		(await next).HasError<WriteNotAllowedError>().Should().BeTrue();
	}
}
