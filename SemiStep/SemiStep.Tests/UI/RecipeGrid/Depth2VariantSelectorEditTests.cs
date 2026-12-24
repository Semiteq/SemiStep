using Avalonia.Headless.XUnit;

using AwesomeAssertions;

using SemiStep.Core.Recipes;

using SemiStep.Tests.UI.Helpers;

using SemiStep.UI.RecipeGrid;

using Xunit;

namespace SemiStep.Tests.UI.RecipeGrid;

[Trait("Component", "UI")]
[Trait("Area", "NestedActions")]
[Trait("Category", "Integration")]
public sealed class Depth2VariantSelectorEditTests : IAsyncLifetime
{
	private const string VariantConfig = "Standalone/VariantPressure";
	private const int Depth2ActionId = 700;
	private const string OuterSelector = "outer_mode";
	private const string InnerSelector = "inner_mode";
	private const string SharedDeepKey = "deep_value";
	private const string DeepBranchOnlyKey = "deep_only";

	private readonly UIFixture _fixture = new();
	private CanonicalRecipeGridSurface _surface = null!;

	public async ValueTask InitializeAsync()
	{
		await _fixture.InitializeAsync(VariantConfig);
		_surface = _fixture.CreateCanonicalSurface();
		_surface.Initialize();
	}

	public ValueTask DisposeAsync()
	{
		return _fixture.DisposeAsync();
	}

	[AvaloniaFact]
	public void OuterSelectorSwitch_SeedsInnerDefaultThenDeeperVariant_KeepsDeeperKeyAcrossUndoRedo()
	{
		_fixture.Coordinator.AppendStep(Depth2ActionId);
		var initialRow = _surface.RecipeRows.Single();
		initialRow.GetPropertyValue(OuterSelector).Should().Be(2);
		initialRow.GetPropertyValue(SharedDeepKey).Should().Be(777f);

		initialRow.SetPropertyValue(OuterSelector, "1");

		var afterSwitch = _surface.RecipeRows.Single();
		AssertDepth2InnerBranchState(afterSwitch);
		AssertSessionStepInnerBranchState(_fixture.Coordinator.CurrentRecipe.Steps[0]);

		_fixture.Coordinator.Undo();

		var afterUndo = _surface.RecipeRows.Single();
		afterUndo.GetPropertyValue(OuterSelector).Should().Be(2);
		afterUndo.GetPropertyValue(SharedDeepKey).Should().Be(777f);
		afterUndo.GetPropertyValue(InnerSelector).Should().BeNull();
		afterUndo.GetPropertyValue(DeepBranchOnlyKey).Should().BeNull();

		_fixture.Coordinator.Redo();

		AssertDepth2InnerBranchState(_surface.RecipeRows.Single());
		AssertSessionStepInnerBranchState(_fixture.Coordinator.CurrentRecipe.Steps[0]);
	}

	private static void AssertDepth2InnerBranchState(RecipeRowViewModel row)
	{
		row.GetPropertyValue(OuterSelector).Should().Be(1);
		row.GetPropertyValue(InnerSelector).Should().Be(2, "inner selector default must be seeded by convergence");
		row.GetPropertyValue(SharedDeepKey).Should().Be(
			4444f,
			"deeper shared key is active under the seeded inner branch default and must survive the drop list");
		row.GetPropertyValue(DeepBranchOnlyKey).Should().Be(55f);
	}

	private static void AssertSessionStepInnerBranchState(Step step)
	{
		step.Properties[new PropertyId(OuterSelector)].AsInt().Should().Be(1);
		step.Properties[new PropertyId(InnerSelector)].AsInt().Should().Be(2);
		step.Properties[new PropertyId(SharedDeepKey)].AsFloat().Should().Be(4444f);
		step.Properties[new PropertyId(DeepBranchOnlyKey)].AsFloat().Should().Be(55f);
	}
}
