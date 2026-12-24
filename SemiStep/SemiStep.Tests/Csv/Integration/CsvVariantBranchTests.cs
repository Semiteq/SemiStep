using System.Collections.Immutable;

using AwesomeAssertions;

using Microsoft.Extensions.Logging.Abstractions;

using SemiStep.Core.Recipes;
using SemiStep.Core.Recipes.Clipboard;
using SemiStep.Core.Recipes.Helpers;
using SemiStep.Core.Recipes.Import;
using SemiStep.Tests.Helpers;

using Xunit;

namespace SemiStep.Tests.Csv.Integration;

[Trait("Category", "Integration")]
[Trait("Component", "Csv")]
[Trait("Area", "ImportValidation")]
public sealed class CsvVariantBranchTests
{
	[Fact]
	public void FileDeserialize_SelectorFieldAfterValueField_ValidatesAgainstActiveBranchRange()
	{
		var config = VariantBranchTestFixture.BuildConfiguration();
		var registry = new RecipeMetadataRegistry(config);
		var fileSerializer = new CsvFileSerializer(registry, new CsvRowConverter(registry, config));
		var header = "action;pressure_value;pressure_source;comment\n";

		var validBranchTwo = fileSerializer.Deserialize($"{header}700;5000;2;ok\n");

		validBranchTwo.IsSuccess.Should().BeTrue(
			"5000 is valid for branch 2 pressure_pa even though it exceeds branch 1 percent max");
		validBranchTwo.Value.Steps[0].Properties[new PropertyId("pressure_value")].AsFloat().Should().Be(5000f);

		var invalidForBranchOne = fileSerializer.Deserialize($"{header}700;5000;1;ok\n");

		invalidForBranchOne.IsFailed.Should().BeTrue("5000 exceeds active branch 1 percent max 100");
		invalidForBranchOne.Errors.Should().Contain(error => error.Message.Contains("pressure_value"));
	}

	[Fact]
	public void FileRoundtrip_PreservesVariantValueValidOnlyInBranchTwo()
	{
		var config = VariantBranchTestFixture.BuildConfiguration();
		var registry = new RecipeMetadataRegistry(config);
		var fileSerializer = new CsvFileSerializer(registry, new CsvRowConverter(registry, config));
		var step = StepInitializer.Create(registry.GetAction(VariantBranchTestFixture.PressureActionId).Value, registry)
			.WithProperty("pressure_value", PropertyValue.FromFloat(7500f));

		var serialized = fileSerializer.Serialize(new Recipe([step]));
		var deserialized = fileSerializer.Deserialize(serialized);

		deserialized.IsSuccess.Should().BeTrue(string.Join("; ", deserialized.Errors.Select(error => error.Message)));
		deserialized.Value.Steps[0].Properties[new PropertyId("pressure_value")].AsFloat().Should().Be(7500f);
	}

	[Fact]
	public async Task CsvRoundtrip_RieEtchSubactionKeys_AreNoLongerDropped()
	{
		var config = await ShippedConfigLocator.LoadAsync("RIE");
		var registry = new RecipeMetadataRegistry(config);
		var fileSerializer = new CsvFileSerializer(registry, new CsvRowConverter(registry, config));
		var step = StepInitializer.Create(registry.GetAction(300).Value, registry)
			.WithProperty("icp_match", PropertyValue.FromInt(2))
			.WithProperty("rie_match", PropertyValue.FromInt(2))
			.WithProperty("icp_load", PropertyValue.FromFloat(42f))
			.WithProperty("rie_load", PropertyValue.FromFloat(43f));

		var csv = fileSerializer.Serialize(new Recipe([step]));
		var result = fileSerializer.Deserialize(csv);

		result.IsSuccess.Should().BeTrue(string.Join("; ", result.Errors.Select(error => error.Message)));
		var roundtripped = result.Value.Steps[0];
		roundtripped.Properties[new PropertyId("icp_load")].AsFloat().Should().Be(42f);
		roundtripped.Properties[new PropertyId("rie_load")].AsFloat().Should().Be(43f);
		new ImportedRecipeValidator(registry).Validate(result.Value).IsSuccess.Should().BeTrue();
	}

	[Fact]
	public void UncoveredOrMissingSelector_SkipsVariantRangeInCsvAndImportValidation()
	{
		var config = VariantBranchTestFixture.BuildConfiguration();
		var registry = new RecipeMetadataRegistry(config);
		var fileSerializer = new CsvFileSerializer(registry, new CsvRowConverter(registry, config));
		var header = "action;pressure_value;pressure_source;comment\n";

		var uncoveredCsv = fileSerializer.Deserialize($"{header}700;5000;3;ok\n");
		var missingSelectorCsv = fileSerializer.Deserialize($"{header}700;5000;;ok\n");

		uncoveredCsv.IsSuccess.Should().BeTrue(string.Join("; ", uncoveredCsv.Errors.Select(error => error.Message)));
		missingSelectorCsv.IsSuccess.Should().BeTrue(string.Join("; ", missingSelectorCsv.Errors.Select(error => error.Message)));

		var validator = new ImportedRecipeValidator(registry);
		var value = PropertyValue.FromFloat(5000f);
		var uncoveredStep = new Step(
			700,
			ImmutableDictionary<PropertyId, PropertyValue>.Empty
				.Add(new PropertyId("pressure_source"), PropertyValue.FromInt(3))
				.Add(new PropertyId("pressure_value"), value));
		var missingSelectorStep = new Step(
			700,
			ImmutableDictionary<PropertyId, PropertyValue>.Empty.Add(new PropertyId("pressure_value"), value));

		validator.Validate(new Recipe([uncoveredStep])).IsSuccess.Should().BeTrue(
			"selector 3 is a valid group member with no variant for pressure_value, so its range is skipped");
		validator.Validate(new Recipe([missingSelectorStep])).IsSuccess.Should().BeTrue(
			"missing selector leaves no active variant for pressure_value, so its range is skipped");
	}

	[Fact]
	public void ClipboardTsvFollowedByImportValidation_EnforcesActiveBranchRange()
	{
		var config = VariantBranchTestFixture.BuildConfiguration();
		var registry = new RecipeMetadataRegistry(config);
		var clipboard = new ClipboardSerializer(registry, NullLogger<ClipboardSerializer>.Instance);
		var validator = new ImportedRecipeValidator(registry);

		var branchOneTsv = clipboard.DeserializeSteps("700\t150\t1\tbranch1\n");
		branchOneTsv.IsSuccess.Should().BeTrue("clipboard parsing does not range-check branch values");
		validator.Validate(branchOneTsv.Value).IsFailed.Should().BeTrue("150 exceeds branch 1 percent max");

		var branchTwoTsv = clipboard.DeserializeSteps("700\t150\t2\tbranch2\n");
		branchTwoTsv.IsSuccess.Should().BeTrue();
		validator.Validate(branchTwoTsv.Value).IsSuccess.Should().BeTrue("150 is within branch 2 pressure_pa range");
	}
}
