using Avalonia.Controls;

using AwesomeAssertions;

using SemiStep.UI.RecipeGrid.Transposed;

using Xunit;

namespace SemiStep.Tests.UI.RecipeGrid.Transposed;

[Trait("Component", "UI")]
[Trait("Area", "AvaloniaVersionGuard")]
[Trait("Category", "Unit")]
public sealed class AvaloniaVersionGuardTests
{
	// The Avalonia version the transposed view's container-lifecycle overrides were verified against.
	private const string VerifiedAvaloniaVersion = "12.0.5";

	[Fact]
	public void ReferencedAvaloniaVersion_IsTheVerifiedOne()
	{
		var referencedVersion = typeof(ListBox).Assembly.GetName().Version?.ToString(3);

		referencedVersion.Should().Be(
			VerifiedAvaloniaVersion,
			$"{nameof(TransposedStepListBox)} and {nameof(TransposedColumnsPanel)} override Avalonia container "
			+ "lifecycle internals; re-verify both against the new version as described in "
			+ "docs/architecture/recipe-grid-surface.md, then update the constant");
	}
}
