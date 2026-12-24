using System.Collections.Immutable;
using System.Globalization;

using FluentResults;

using SemiStep.Core.Configuration;
using SemiStep.Core.Recipes.Errors;
using SemiStep.Core.Recipes.Import.Errors;

namespace SemiStep.Core.Recipes.Import;

public sealed class CsvRowConverter(RecipeMetadataRegistry recipeMetadataRegistry, AppConfiguration config)
{
	private const char Separator = ';';
	private const string ActionColumnKey = StepValueParser.ActionColumnKey;

	private readonly List<string> _columnOrder = [.. config.Columns.Values
		.Where(c => c.SaveToCsv)
		.Select(c => c.Key)];

	public IReadOnlyList<string> ColumnOrder => _columnOrder;

	public Result<Step> Convert(string csvLine)
	{
		var rawFields = csvLine.Split(Separator);

		var actionIndex = _columnOrder.IndexOf(ActionColumnKey);
		if (actionIndex < 0 || actionIndex >= rawFields.Length)
		{
			return Result.Fail(new ActionColumnNotFoundError());
		}

		var rawAction = rawFields[actionIndex].Trim();
		if (string.IsNullOrWhiteSpace(rawAction))
		{
			return Result.Fail(new ActionColumnEmptyError());
		}

		if (!int.TryParse(rawAction, NumberStyles.Integer, CultureInfo.InvariantCulture, out var actionKey))
		{
			return Result.Fail(new ActionValueNotIntegerError(rawAction));
		}

		var actionResult = recipeMetadataRegistry.GetAction(actionKey);
		if (actionResult.IsFailed)
		{
			return Result.Fail(new ActionByIdNotFoundError(actionKey));
		}

		var actionDef = actionResult.Value;
		var errors = new List<IError>();
		var candidateStep = new Step(actionKey, ParseFields(actionDef, rawFields, errors));

		if (errors.Count > 0)
		{
			return Result.Fail(errors);
		}

		ValidateVariantRanges(actionDef, candidateStep, errors);
		return errors.Count > 0 ? Result.Fail(errors) : Result.Ok(candidateStep);
	}

	private ImmutableDictionary<PropertyId, PropertyValue> ParseFields(
		ActionDefinition actionDef,
		string[] rawFields,
		List<IError> errors)
	{
		var slotsByKey = actionDef.Properties.ToDictionary(p => p.Key, StringComparer.OrdinalIgnoreCase);
		var properties = ImmutableDictionary.CreateBuilder<PropertyId, PropertyValue>();

		for (var i = 0; i < _columnOrder.Count && i < rawFields.Length; i++)
		{
			var columnKey = _columnOrder[i];
			if (columnKey == ActionColumnKey)
			{
				continue;
			}

			var rawValue = rawFields[i].Trim();
			if (string.IsNullOrWhiteSpace(rawValue)
				|| !slotsByKey.TryGetValue(columnKey, out var slot)
				|| !config.Columns.TryGetValue(columnKey, out var columnDef)
				|| !config.Properties.TryGetValue(columnDef.PropertyTypeId, out var propertyTypeDef))
			{
				continue;
			}

			var parseResult = PropertyParser.Parse(rawValue, propertyTypeDef);
			if (parseResult.IsFailed)
			{
				AddColumnErrors(columnKey, parseResult.Errors, errors);
				continue;
			}

			var isVariantSlot = slot.BranchVariants is { Count: > 0 };
			if (!isVariantSlot && !ValidateRange(columnKey, propertyTypeDef, parseResult.Value.Value, errors))
			{
				continue;
			}

			properties.Add(new PropertyId(columnKey), parseResult.Value);
		}

		return properties.ToImmutable();
	}

	private void ValidateVariantRanges(ActionDefinition actionDef, Step candidateStep, List<IError> errors)
	{
		foreach (var slot in actionDef.Properties)
		{
			if (slot.BranchVariants is not { Count: > 0 }
				|| !candidateStep.Properties.TryGetValue(new PropertyId(slot.Key), out var propertyValue))
			{
				continue;
			}

			var effective = EffectiveActionPropertyResolver.Resolve(slot, candidateStep.Properties);
			if (!effective.IsActive)
			{
				continue;
			}

			var propertyTypeResult = recipeMetadataRegistry.GetProperty(effective.PropertyTypeId);
			if (propertyTypeResult.IsFailed)
			{
				AddColumnErrors(slot.Key, propertyTypeResult.Errors, errors);
				continue;
			}

			ValidateRange(slot.Key, propertyTypeResult.Value, propertyValue.Value, errors);
		}
	}

	private static bool ValidateRange(
		string columnKey,
		PropertyTypeDefinition propertyTypeDef,
		object value,
		List<IError> errors)
	{
		var validationResult = PropertyValidator.Validate(propertyTypeDef, value);
		if (!validationResult.IsFailed)
		{
			return true;
		}

		AddColumnErrors(columnKey, validationResult.Errors, errors);
		return false;
	}

	private static void AddColumnErrors(string columnKey, IEnumerable<IError> reasons, List<IError> errors)
	{
		foreach (var error in reasons)
		{
			errors.Add(new AtColumnError(columnKey, error));
		}
	}
}
