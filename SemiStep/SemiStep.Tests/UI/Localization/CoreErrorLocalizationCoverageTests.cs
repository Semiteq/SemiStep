using AwesomeAssertions;

using FluentResults;

using SemiStep.Core.Configuration;
using SemiStep.Core.Plc;
using SemiStep.Core.Plc.S7.Protocol;
using SemiStep.Core.Plc.Sync;
using SemiStep.Core.Plc.Sync.Ownership;
using SemiStep.Core.Recipes;
using SemiStep.Core.Recipes.Analysis.Warnings;
using SemiStep.Core.Recipes.Clipboard.Errors;
using SemiStep.Core.Recipes.Errors;
using SemiStep.Core.Recipes.Formulas.Errors;
using SemiStep.Core.Recipes.Import.Errors;
using SemiStep.Core.Recipes.Import.Warnings;
using SemiStep.Core.Shared;

using SemiStep.UI.Localization;

using Xunit;

namespace SemiStep.Tests.UI.Localization;

[Trait("Component", "UI")]
[Trait("Area", "Localization")]
[Trait("Category", "Unit")]
public sealed class CoreErrorLocalizationCoverageTests
{
	private static readonly IReadOnlyDictionary<Type, IReason> _typeData = new Dictionary<Type, IReason>
	{
		[typeof(ConnectionLostError)] =
			new ConnectionLostError(),
		[typeof(NotConnectedError)] =
			new NotConnectedError(),
		[typeof(ProtocolVersionMismatchError)] =
			new ProtocolVersionMismatchError(2, 1),
		[typeof(ProtocolVersionReadIncompleteError)] =
			new ProtocolVersionReadIncompleteError(2, 4),
		[typeof(PlcDataTooShortError)] =
			new PlcDataTooShortError(3, 18),
		[typeof(ReconnectTakeUnsubscribedError)] =
			new ReconnectTakeUnsubscribedError(),
		[typeof(SyncEnableCancelledError)] =
			new SyncEnableCancelledError(),
		[typeof(SyncEnableFailedError)] =
			new SyncEnableFailedError("connection refused"),
		[typeof(SyncOwnershipUnavailableError)] =
			new SyncOwnershipUnavailableError(),
		[typeof(OwnedByUnknownInstanceError)] =
			new OwnedByUnknownInstanceError(),
		[typeof(GridStyleConfigMissingError)] =
			new GridStyleConfigMissingError(),
		[typeof(GridStyleSectionMissingError)] =
			new GridStyleSectionMissingError("colors"),
		[typeof(GridStyleOrientationInvalidError)] =
			new GridStyleOrientationInvalidError("x", "rows_as_steps", "columns_as_steps"),
		[typeof(GridStyleKeyMissingError)] =
			new GridStyleKeyMissingError("colors.cells", "depth_0"),
		[typeof(GridStyleHexColorInvalidError)] =
			new GridStyleHexColorInvalidError("colors.cells", "depth_0", "zzz"),
		[typeof(GridStyleWeightOutOfRangeError)] =
			new GridStyleWeightOutOfRangeError("colors.cells.execution", "running_weight", 1.5),
		[typeof(GridStyleConfigNotFoundError)] =
			new GridStyleConfigNotFoundError("config/ui/grid_style.yaml"),
		[typeof(GridStyleLoadFailedError)] =
			new GridStyleLoadFailedError("grid_style.yaml"),
		[typeof(GridStyleSaveFailedError)] =
			new GridStyleSaveFailedError("grid_style.yaml"),
		[typeof(RecipeActiveError)] =
			new RecipeActiveError(),
		[typeof(RecipeNotCommittedError)] =
			new RecipeNotCommittedError(),
		[typeof(RecipeLengthMismatchError)] =
			new RecipeLengthMismatchError(4, RecipeLengthFault.ArrayExhausted, PropertyType.Int),
		[typeof(WriteVerificationFailedError)] =
			new WriteVerificationFailedError(3),
		[typeof(PlcCommandFailedError)] =
			new PlcCommandFailedError(),
		[typeof(ComparisonReadsFailedError)] =
			new ComparisonReadsFailedError(),
		[typeof(ConflictUnresolvedError)] =
			new ConflictUnresolvedError(dialogShowFailed: false),
		[typeof(PlcRecipeNotLoadedError)] =
			new PlcRecipeNotLoadedError([new Error("x")]),
		[typeof(PlcTakeReadFailedError)] =
			new PlcTakeReadFailedError(isLinkLossDeclared: true),
		[typeof(PlcRecipeAbsentWarning)] =
			new PlcRecipeAbsentWarning(),
		[typeof(OwnedByAnotherInstanceError)] =
			new OwnedByAnotherInstanceError(new OwnerInfo(1, "MACHINE", "alice", DateTimeOffset.UnixEpoch)),
		[typeof(FormulaComputationFailedError)] =
			new FormulaComputationFailedError("temp", new Error("min > max")),
		[typeof(AtStepError)] =
			new AtStepError(1, new Error("x")),
		[typeof(AtColumnError)] =
			new AtColumnError("k", new Error("x")),
		[typeof(AtRowError)] =
			new AtRowError(1, new Error("x")),
		[typeof(ActionColumnNotFoundError)] =
			new ActionColumnNotFoundError(),
		[typeof(ClipboardParseFailedError)] =
			new ClipboardParseFailedError(),
		[typeof(ColumnCountMismatchError)] =
			new ColumnCountMismatchError(1, 4, 5),
		[typeof(NoValidStepsError)] =
			new NoValidStepsError(),
		[typeof(ActionColumnEmptyError)] =
			new ActionColumnEmptyError(),
		[typeof(ActionValueNotIntegerError)] =
			new ActionValueNotIntegerError("abc"),
		[typeof(CsvBodyEmptyError)] =
			new CsvBodyEmptyError(),
		[typeof(CsvHeaderMismatchError)] =
			new CsvHeaderMismatchError("a; b", "a; c"),
		[typeof(RecipeFileNotFoundError)] =
			new RecipeFileNotFoundError("recipe.csv"),
		[typeof(RecipeLoadFailedError)] =
			new RecipeLoadFailedError("recipe.csv"),
		[typeof(RecipeSaveFailedError)] =
			new RecipeSaveFailedError("recipe.csv"),
		[typeof(PropertyValueTypeMismatchError)] =
			new PropertyValueTypeMismatchError("int", "Int32", "temperature"),
		[typeof(UnsupportedPropertySystemTypeError)] =
			new UnsupportedPropertySystemTypeError("decimal"),
		[typeof(GroupValueNotIntegerError)] =
			new GroupValueNotIntegerError(PropertyType.String),
		[typeof(ValueBelowMinimumError)] =
			new ValueBelowMinimumError(3, 10, "temperature"),
		[typeof(ValueAboveMaximumError)] =
			new ValueAboveMaximumError(500, 100, "temperature"),
		[typeof(StringContainsNulError)] =
			new StringContainsNulError("label"),
		[typeof(StringTooLongError)] =
			new StringTooLongError(20, 8, "label"),
		[typeof(ActionByIdNotFoundError)] =
			new ActionByIdNotFoundError(42),
		[typeof(ActionByNameNotFoundError)] =
			new ActionByNameNotFoundError("Heat"),
		[typeof(PropertyNotFoundError)] =
			new PropertyNotFoundError("temperature"),
		[typeof(ColumnNotFoundError)] =
			new ColumnNotFoundError("temp"),
		[typeof(ColumnNotActiveError)] =
			new ColumnNotActiveError("pressure_value", "Pressure test"),
		[typeof(GroupNotFoundError)] =
			new GroupNotFoundError("valves"),
		[typeof(ValueNotInGroupError)] =
			new ValueNotInGroupError(7, "valves"),
		[typeof(NoStateToUndoError)] =
			new NoStateToUndoError(),
		[typeof(NoStateToRedoError)] =
			new NoStateToRedoError(),
		[typeof(InsertIndexOutOfRangeError)] =
			new InsertIndexOutOfRangeError(5, 3),
		[typeof(StepIndexOutOfRangeError)] =
			new StepIndexOutOfRangeError(5, 3),
		[typeof(PropertyValueParseError)] =
			new PropertyValueParseError("abc", "integer"),
		[typeof(MaxLoopNestingDepthExceededError)] =
			new MaxLoopNestingDepthExceededError(3, 5),
		[typeof(IterationCountUnsupportedTypeError)] =
			new IterationCountUnsupportedTypeError(PropertyType.String, 42),
		[typeof(UnmatchedEndForWarning)] =
			new UnmatchedEndForWarning(1),
		[typeof(UnclosedForLoopWarning)] =
			new UnclosedForLoopWarning(1),
		[typeof(RowCountMismatchWarning)] =
			new RowCountMismatchWarning("recipe.csv", 5, 3)
	};

	private static readonly IReadOnlyList<IReason> _additionalFaultSamples =
	[
		new RecipeLengthMismatchError(-1, RecipeLengthFault.NegativeStepCount),
		new RecipeLengthMismatchError(2, RecipeLengthFault.ArrayHasLeftovers, PropertyType.Float),
	];

	[Fact]
	public void EveryPublicCoreReasonType_HasSampleAndLocalizesUnderRussianCulture()
	{
		using (ResourcesCultureScope.Use("ru"))
		{
			PublicCoreErrorTypes().Should().NotBeEmpty(
				"the coverage loop must not pass vacuously if all public Core errors became internal");
			PublicCoreWarningTypes().Should().NotBeEmpty(
				"the coverage loop must not pass vacuously if all public Core warnings became internal");

			foreach (var reasonType in PublicCoreReasonTypes())
			{
				_typeData.Should().ContainKey(
					reasonType,
					"every public Core Error/Warning subclass needs a sample in _typeData");
			}

			foreach (var sample in AllSamples())
			{
				var localized = ReasonLocalizer.Localize(sample);

				localized.Should().NotBeNullOrEmpty(
					"{0} must localize to a non-empty sentence",
					sample.GetType().Name);
				localized.Should().NotBe(
					sample.Message,
					"{0} needs a ReasonLocalizer switch case producing localized text under ru",
					sample.GetType().Name);
			}
		}
	}

	[Fact]
	public void EveryPublicCoreReasonType_UnderEnglishCulture_LocalizesToItsOwnMessage()
	{
		using (ResourcesCultureScope.Use("en"))
		{
			var mismatches = AllSamples()
				.Where(sample => ReasonLocalizer.Localize(sample) != sample.Message)
				.Select(sample => sample.Message)
				.ToList();

			mismatches.Should().BeEmpty("the English resource text must match the Core message for the same arguments");
		}
	}

	private static IEnumerable<IReason> AllSamples()
	{
		return PublicCoreReasonTypes()
			.Select(reasonType => _typeData[reasonType])
			.Concat(_additionalFaultSamples);
	}

	private static IEnumerable<Type> PublicCoreReasonTypes()
	{
		return PublicCoreErrorTypes().Concat(PublicCoreWarningTypes());
	}

	private static IEnumerable<Type> PublicCoreErrorTypes()
	{
		return typeof(OwnedByAnotherInstanceError).Assembly
			.GetTypes()
			.Where(type => type.IsVisible
				&& !type.IsAbstract
				&& typeof(Error).IsAssignableFrom(type)
				&& type != typeof(Error));
	}

	private static IEnumerable<Type> PublicCoreWarningTypes()
	{
		return typeof(Warning).Assembly
			.GetTypes()
			.Where(type => type.IsVisible
				&& !type.IsAbstract
				&& typeof(Warning).IsAssignableFrom(type)
				&& type != typeof(Warning));
	}
}
