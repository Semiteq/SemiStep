using Avalonia.Headless.XUnit;

using AwesomeAssertions;

using SemiStep.Core.Configuration;
using SemiStep.Core.Plc.Configuration;
using SemiStep.Core.Recipes;

using SemiStep.Tests.Config.Helpers;

using SemiStep.UI.RecipeGrid;
using SemiStep.UI.RecipeGrid.Transposed;

using Xunit;

namespace SemiStep.Tests.UI.RecipeGrid;

[Trait("Component", "UI")]
[Trait("Area", "RecipeGrid")]
[Trait("Category", "Unit")]
public sealed class VariantRowSelectorEditTests
{
	private const string VariantConfigName = "VariantPressure";
	private const int PressureActionId = 600;
	private const string SelectorKey = "pressure_source";
	private const string SharedKey = "pressure_value";

	[Fact]
	public async Task SelectorWithOnlySharedVariantKey_RaisesSelectorValueChangedWithSharedKeyInSeed()
	{
		var (registry, action, step) = await LoadVariantStepAsync(PressureActionId);
		var row = CreateRow(step, action, registry);
		var edits = new List<SelectorEdit>();
		var writes = new List<string>();
		row.SelectorValueChanged += edits.Add;
		row.PropertyValueChanged += (key, _) => writes.Add(key);

		row.SetPropertyValue(SelectorKey, "2");

		edits.Should().ContainSingle("pressure_source has no unbranched dependents, only a variant Path");
		edits[0].SelectorKey.Should().Be(SelectorKey);
		edits[0].ColumnsToSeed.Should().Contain(SharedKey);
		edits[0].ColumnsToSeed.Count(key => key == SharedKey).Should().Be(1);
		edits[0].ColumnsToDrop.Should().NotContain(SharedKey);
		writes.Should().BeEmpty();
	}

	[Fact]
	public async Task NonSelectorValueEdit_DoesNotEnterSelectorDiff()
	{
		var (registry, action, step) = await LoadVariantStepAsync(PressureActionId);
		var row = CreateRow(step, action, registry);
		var edits = new List<SelectorEdit>();
		var writes = new List<(string Key, string? Value)>();
		row.SelectorValueChanged += edits.Add;
		row.PropertyValueChanged += (key, value) => writes.Add((key, value));

		row.SetPropertyValue(SharedKey, "75");

		edits.Should().BeEmpty();
		writes.Should().Equal((SharedKey, "75"));
	}

	[Fact]
	public async Task VariantSwitch_ReplacesDictionaries_AndUnrelatedOrSameVariantUpdateKeepsThem()
	{
		var (registry, action, step) = await LoadVariantStepAsync(PressureActionId);
		var row = CreateRow(step, action, registry);
		var percentUnits = registry.GetProperty("percent").Value.Units;
		var pressureUnits = registry.GetProperty("pressure_pa").Value.Units;
		row.ColumnUnits[SharedKey].Should().Be(percentUnits);
		var initialUnits = row.ColumnUnits;
		var initialFormats = row.ColumnFormatKinds;
		var notifications = new List<string?>();
		row.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);

		var sameVariantDifferentValue = row.CurrentStep.WithProperty(SharedKey, PropertyValue.FromFloat(75f));
		row.UpdateStep(sameVariantDifferentValue);
		row.UpdateStep(sameVariantDifferentValue);

		row.ColumnUnits.Should().BeSameAs(initialUnits);
		row.ColumnFormatKinds.Should().BeSameAs(initialFormats);
		notifications.Should().NotContain(nameof(RecipeRowViewModel.ColumnUnits));
		notifications.Should().NotContain(nameof(RecipeRowViewModel.ColumnFormatKinds));

		notifications.Clear();
		var sensorStep = step.WithProperty(SelectorKey, PropertyValue.FromInt(2))
			.WithProperty(SharedKey, PropertyValue.FromFloat(1000f));
		row.UpdateStep(sensorStep);

		notifications.Should().Contain(nameof(RecipeRowViewModel.ColumnUnits));
		notifications.Should().Contain(nameof(RecipeRowViewModel.ColumnFormatKinds));
		row.ColumnUnits.Should().NotBeSameAs(initialUnits);
		row.ColumnFormatKinds.Should().NotBeSameAs(initialFormats);
		row.ColumnUnits[SharedKey].Should().Be(pressureUnits).And.NotBe(percentUnits);
	}

	[Fact]
	public async Task NonVariantAction_UpdateStepKeepsMetadataReferencesAndRaisesNoMetadataNotification()
	{
		var configResult = await ConfigTestHelper.LoadStandaloneCaseAsync("NestedActionsValid");
		configResult.IsSuccess.Should().BeTrue();
		var registry = new RecipeMetadataRegistry(configResult.Value);
		var action = registry.GetAction(300).Value;
		var step = StepInitializer.Create(action, registry);
		var row = CreateRow(step, action, registry);
		var units = row.ColumnUnits;
		var formats = row.ColumnFormatKinds;
		var notifications = new List<string?>();
		row.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);

		row.UpdateStep(step.WithProperty("sub_value", PropertyValue.FromFloat(10f)));

		row.ColumnUnits.Should().BeSameAs(units);
		row.ColumnFormatKinds.Should().BeSameAs(formats);
		notifications.Should().NotContain(nameof(RecipeRowViewModel.ColumnUnits));
		notifications.Should().NotContain(nameof(RecipeRowViewModel.ColumnFormatKinds));
	}

	[Fact]
	public async Task ParameterCellViewModel_RaisesUnitsAndFormatKind_OnVariantChangeOnly()
	{
		var (registry, action, step) = await LoadVariantStepAsync(PressureActionId);
		var row = CreateRow(step, action, registry);
		var descriptor = new ParameterDescriptor(SharedKey, "Pressure", ColumnTypes.PropertyField, false);
		using var cell = new ParameterCellViewModelFactory(registry, new ComboBoxItemsProvider(registry))
			.Create(row, descriptor);
		var pressureUnits = registry.GetProperty("pressure_pa").Value.Units;
		var notifications = new List<string?>();
		cell.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);
		cell.Units.Should().Be(row.ColumnUnits[SharedKey]);

		row.UpdateStep(step.WithProperty(SharedKey, PropertyValue.FromFloat(80f)));

		notifications.Should().NotContain(nameof(ParameterCellViewModel.Units));
		notifications.Should().NotContain(nameof(ParameterCellViewModel.FormatKind));

		notifications.Clear();
		row.UpdateStep(step.WithProperty(SelectorKey, PropertyValue.FromInt(2)));

		notifications.Should().Contain(nameof(ParameterCellViewModel.Units));
		notifications.Should().Contain(nameof(ParameterCellViewModel.FormatKind));
		cell.Units.Should().Be(pressureUnits);
	}

	[Fact]
	public void FormatKindSwitch_UpdatesRowAndCellFormatKind()
	{
		var percent = new PropertyTypeDefinition("percent", "float", "numeric", "%", 0, 100, null);
		var duration = new PropertyTypeDefinition("duration_hms", "float", "time_hms", "s", 0, 200000, null);
		var registry = BuildInMemoryVariantRegistry(percent, duration, "50", "90");
		var action = registry.GetAction(900).Value;
		var step = StepInitializer.Create(action, registry);
		var row = CreateRow(step, action, registry);
		var descriptor = new ParameterDescriptor("mix", "Mix", ColumnTypes.PropertyField, false);
		using var cell = new ParameterCellViewModelFactory(registry, new ComboBoxItemsProvider(registry))
			.Create(row, descriptor);
		cell.FormatKind.Should().Be("numeric");

		row.UpdateStep(step.WithProperty("source", PropertyValue.FromInt(2)));

		row.ColumnFormatKinds["mix"].Should().Be("time_hms");
		cell.FormatKind.Should().Be("time_hms");
	}

	[AvaloniaFact]
	public void ColumnWidth_UnitSlotAndRepresentatives_IncludeVariantPropertyTypes()
	{
		var percent = new PropertyTypeDefinition("percent", "float", "numeric", "%", 0, 100, null);
		var pressureWide = new PropertyTypeDefinition("pressure_wide", "float", "numeric", "long_pressure", 0, 200000, null);
		var registry = BuildInMemoryVariantRegistry(percent, pressureWide, "50", "1000");
		var calculator = new ColumnWidthCalculator(registry, GridStyleOptions.Default);
		var variantColumn = registry.GetColumn("mix").Value;
		var plainFirstColumn = registry.GetColumn("plain_first").Value;
		var plainSecondColumn = registry.GetColumn("plain_second").Value;

		calculator.IsNumericColumn(variantColumn).Should().BeTrue();
		calculator.UnitSlotWidth(variantColumn.Key).Should().Be(
			calculator.UnitSlotWidth(plainSecondColumn.Key),
			"the variant unit long_pressure is wider than the outer percent unit %");
		calculator.UnitSlotWidth(variantColumn.Key).Should().BeGreaterThan(
			calculator.UnitSlotWidth(plainFirstColumn.Key));
		var variantWidth = GetPixelWidth(calculator.CalculateColumnWidth(variantColumn));
		variantWidth.Should().BeGreaterThan(GetPixelWidth(calculator.CalculateColumnWidth(plainFirstColumn)));
		variantWidth.Should().BeGreaterThanOrEqualTo(GetPixelWidth(calculator.CalculateColumnWidth(plainSecondColumn)));
	}

	private static int GetPixelWidth(Avalonia.Controls.DataGridLength length)
	{
		return (int)length.Value;
	}

	private static async Task<(RecipeMetadataRegistry Registry, ActionDefinition Action, Step Step)> LoadVariantStepAsync(
		int actionId)
	{
		var configResult = await ConfigTestHelper.LoadStandaloneCaseAsync(VariantConfigName);
		configResult.IsSuccess.Should().BeTrue();
		var registry = new RecipeMetadataRegistry(configResult.Value);
		var action = registry.GetAction(actionId).Value;
		return (registry, action, StepInitializer.Create(action, registry));
	}

	private static RecipeRowViewModel CreateRow(
		Step step,
		ActionDefinition action,
		RecipeMetadataRegistry registry)
	{
		return new RecipeRowViewModel(
			1,
			step,
			action,
			registry,
			new ComboBoxItemsProvider(registry),
			RecipeRowViewModel.BuildInapplicableColumns(action, step, registry));
	}

	private static RecipeMetadataRegistry BuildInMemoryVariantRegistry(
		PropertyTypeDefinition firstType,
		PropertyTypeDefinition secondType,
		string firstDefault,
		string secondDefault)
	{
		var enumType = new PropertyTypeDefinition("enum", "int", "numeric", null, 0, 100, null);
		var stringType = new PropertyTypeDefinition("string", "string", "text", null, null, null, 32);
		var properties = new[]
		{
			enumType, firstType, secondType, stringType
		};
		var groups = new Dictionary<string, GroupDefinition>
		{
			["source_group"] = new("source_group", new Dictionary<int, string> { [1] = "One", [2] = "Two" })
		};
		var columns = new Dictionary<string, GridColumnDefinition>
		{
			["action"] = new("action", "action_combo_box", "Action", "enum", false, true),
			["source"] = new("source", "action_target_combo_box", "Source", "enum", false, true),
			["mix"] = new("mix", "property_field", "Mix", firstType.Id, false, true),
			["plain_first"] = new("plain_first", "property_field", "First", firstType.Id, false, true),
			["plain_second"] = new("plain_second", "property_field", "Second", secondType.Id, false, true)
		};
		var actions = new Dictionary<int, ActionDefinition>
		{
			[900] = new(
				900,
				"Variant root",
				DeployDuration.Immediate,
				[
					new ActionPropertyDefinition(
						"source",
						"source_group",
						"enum",
						"1",
						Targets: new Dictionary<int, int> { [1] = 9001, [2] = 9002 })
				],
				role: ActionRole.Action),
			[9001] = new(
				9001,
				"Branch one",
				DeployDuration.Immediate,
				[new ActionPropertyDefinition("mix", null, firstType.Id, firstDefault)],
				role: ActionRole.Subaction),
			[9002] = new(
				9002,
				"Branch two",
				DeployDuration.Immediate,
				[new ActionPropertyDefinition("mix", null, secondType.Id, secondDefault)],
				role: ActionRole.Subaction)
		};
		var configuration = new AppConfiguration(
			properties.ToDictionary(p => p.Id),
			columns,
			groups,
			actions,
			GridStyleOptions.Default,
			PlcConfiguration.Default,
			new AppUiOptions("en"));
		return new RecipeMetadataRegistry(configuration);
	}
}
