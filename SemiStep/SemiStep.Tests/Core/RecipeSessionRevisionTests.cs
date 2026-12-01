using AwesomeAssertions;

using SemiStep.Core.Recipes;
using SemiStep.Tests.Core.Helpers;

using Xunit;

namespace SemiStep.Tests.Core;

[Trait("Component", "Core")]
[Trait("Area", "Session")]
[Trait("Category", "Integration")]
public sealed class RecipeSessionRevisionTests
{
	private const int ValidStepCount = 1;
	private const int InvalidStepCount = 2;
	private const int RequiredKindChanges = 500;

	[Fact]
	public async Task Revision_ReadWhileAnotherThreadApplies_PairsRecipeWithItsOwnValidity()
	{
		var (_, session, _) = await CoreTestHelper.BuildAsync();
		var driver = new RecipeTestDriver(session);

		var validRecipe = driver.AddWait(1f).Recipe;
		driver.IsValid.Should().BeTrue();
		validRecipe.StepCount.Should().Be(ValidStepCount);

		var invalidRecipe = driver.NewRecipe().AddFor(3).AddWait(1f).Recipe;
		driver.IsValid.Should().BeFalse("the recipe has an unclosed For loop");
		invalidRecipe.StepCount.Should().Be(InvalidStepCount);

		var ct = TestContext.Current.CancellationToken;
		using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);

		var writer = Task.Run(
			() =>
			{
				while (!stop.IsCancellationRequested)
				{
					session.Apply(validRecipe);
					session.Apply(invalidRecipe);
				}
			},
			ct);

		var reader = Task.Run(
			() =>
			{
				try
				{
					return CountMismatchedReads(session, writer, ct);
				}
				finally
				{
					stop.Cancel();
				}
			},
			ct);

		var mismatchedReads = await reader;
		await writer;

		mismatchedReads.Should().Be(0, "one revision read must never pair a recipe with another recipe's validity");
	}

	/// <summary>Stops early when the writer ends, so a faulted writer fails the test instead of hanging it.</summary>
	private static int CountMismatchedReads(RecipeSession session, Task writer, CancellationToken ct)
	{
		var mismatchedReads = 0;
		var kindChanges = 0;
		bool? lastKind = null;

		while (kindChanges < RequiredKindChanges && !writer.IsCompleted)
		{
			ct.ThrowIfCancellationRequested();

			var revision = session.Revision;
			var isValidRecipe = revision.Recipe.StepCount == ValidStepCount;
			if (revision.IsValid != isValidRecipe)
			{
				mismatchedReads++;
			}

			if (lastKind != isValidRecipe)
			{
				kindChanges++;
				lastKind = isValidRecipe;
			}
		}

		return mismatchedReads;
	}
}
