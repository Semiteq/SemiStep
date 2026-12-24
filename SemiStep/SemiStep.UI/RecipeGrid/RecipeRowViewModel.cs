using System.Globalization;

using ReactiveUI;

using SemiStep.Core.Recipes;
using SemiStep.Core.Recipes.Helpers;

namespace SemiStep.UI.RecipeGrid;

public sealed class RecipeRowViewModel : ReactiveObject, IDisposable
{
	private const string IndexerName = "Item";
	// U+25BA: the chrome fonts (Segoe UI, Segoe UI Variable) have no U+25B6 and would fall back for it.
	internal const string RunningGlyph = "\u25BA";
	internal const string StopGlyph = "\u25A0";

	private static readonly PropertyValue _emptyValue = PropertyValue.FromString(string.Empty);

	private readonly ActionDefinition _action;
	private readonly RecipeMetadataRegistry _recipeMetadataRegistry;
	private readonly ActionColumnMetadata _actionMetadata;
	private readonly ActionPropertyDefinition[] _variantColumns;
	private readonly ActionPropertyVariant?[] _activeVariants;

	public RecipeRowViewModel(
		int stepNumber,
		Step step,
		ActionDefinition action,
		RecipeMetadataRegistry recipeMetadataRegistry,
		ComboBoxItemsProvider comboBoxItemsProvider,
		IReadOnlySet<string> inapplicableColumns)
	{
		_action = action;
		_recipeMetadataRegistry = recipeMetadataRegistry;
		_actionMetadata = ActionColumnMetadata.For(action, recipeMetadataRegistry, comboBoxItemsProvider);
		_variantColumns = [.. action.Properties.Where(p => p.BranchVariants is { Count: > 0 })];
		_activeVariants = new ActionPropertyVariant?[_variantColumns.Length];
		ColumnUnits = _actionMetadata.Units;
		ColumnFormatKinds = _actionMetadata.FormatKinds;
		CurrentStep = step;
		StepNumber = stepNumber;
		InapplicableColumns = inapplicableColumns;
		if (_variantColumns.Length > 0)
		{
			UpdateVariantMetadata(step.Properties);
		}
	}

	internal Step CurrentStep { get; private set; }

	public int StepNumber
	{
		get;
		private set
		{
			if (field == value)
			{
				return;
			}

			this.RaiseAndSetIfChanged(ref field, value);
			this.RaisePropertyChanged(nameof(StepNumberText));
		}
	}

	/// <summary>
	/// The StepNumberHeader cell text: the step number, after <see cref="RunningGlyph"/> on the running row and
	/// <see cref="StopGlyph"/> on the row a run stopped on.
	/// </summary>
	public string StepNumberText => IsCurrentStep
		? string.Create(CultureInfo.InvariantCulture, $"{RunningGlyph} {StepNumber}")
		: IsStopStep
			? string.Create(CultureInfo.InvariantCulture, $"{StopGlyph} {StepNumber}")
			: StepNumber.ToString(CultureInfo.InvariantCulture);

	public string? StepStartTime
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public int ActionId => CurrentStep.ActionKey;

	public bool IsCurrentStep
	{
		get;
		set
		{
			if (field == value)
			{
				return;
			}

			this.RaiseAndSetIfChanged(ref field, value);
			this.RaisePropertyChanged(nameof(StepNumberText));
		}
	}

	public bool IsPastStep
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public bool IsStopStep
	{
		get;
		set
		{
			if (field == value)
			{
				return;
			}

			this.RaiseAndSetIfChanged(ref field, value);
			this.RaisePropertyChanged(nameof(StepNumberText));
		}
	}

	/// <summary>"(pass/count)" while the loop this row starts is running; null otherwise.</summary>
	public string? LoopPassText
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public int ForDepth
	{
		get;
		set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public IReadOnlySet<string> InapplicableColumns
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public IReadOnlySet<string> ChangedColumns
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	} = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	public IReadOnlyDictionary<string, string?> ColumnUnits
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public IReadOnlyDictionary<string, string> ColumnFormatKinds
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	}

	public IReadOnlyDictionary<string, IReadOnlyList<ComboBoxItemViewModel>> GroupItemsByColumn =>
		_actionMetadata.GroupItemsByColumn;

	public object? this[string columnKey]
	{
		get => GetPropertyValue(columnKey);
		set => SetPropertyValue(columnKey, value?.ToString());
	}

	public event Action<string, string?>? PropertyValueChanged;
	public event Action<int>? ActionChanged;
	public event Action<SelectorEdit>? SelectorValueChanged;

	public void Dispose()
	{
		PropertyValueChanged = null;
		ActionChanged = null;
		SelectorValueChanged = null;
	}

	public void UpdateStep(Step newStep)
	{
		CurrentStep = newStep;
		if (_variantColumns.Length > 0)
		{
			UpdateVariantMetadata(newStep.Properties);
		}

		this.RaisePropertyChanged(IndexerName);
	}

	private void UpdateVariantMetadata(IReadOnlyDictionary<PropertyId, PropertyValue> properties)
	{
		var changed = false;
		for (var index = 0; index < _variantColumns.Length; index++)
		{
			var variant = EffectiveActionPropertyResolver.Resolve(_variantColumns[index], properties).Variant;
			if (!ReferenceEquals(variant, _activeVariants[index]))
			{
				changed = true;
				break;
			}
		}

		if (!changed)
		{
			return;
		}

		var units = new Dictionary<string, string?>(_actionMetadata.Units, StringComparer.OrdinalIgnoreCase);
		var formatKinds = new Dictionary<string, string>(_actionMetadata.FormatKinds, StringComparer.OrdinalIgnoreCase);
		for (var index = 0; index < _variantColumns.Length; index++)
		{
			var variant = EffectiveActionPropertyResolver.Resolve(_variantColumns[index], properties).Variant;
			_activeVariants[index] = variant;
			if (variant is null)
			{
				continue;
			}

			var key = _variantColumns[index].Key;
			var propertyResult = _recipeMetadataRegistry.GetProperty(variant.PropertyTypeId);
			var propertyType = propertyResult.IsSuccess ? propertyResult.Value : null;
			units[key] = propertyType?.Units;
			formatKinds[key] = propertyType?.FormatKind ?? TimeFormatHelper.DefaultFormatKind;
		}

		ColumnUnits = units;
		ColumnFormatKinds = formatKinds;
	}

	public void UpdateStepNumber(int newNumber)
	{
		StepNumber = newNumber;
	}

	public void UpdateStepStartTime(string? formattedTime)
	{
		StepStartTime = formattedTime;
	}

	public bool IsApplicable(string columnKey)
	{
		return !InapplicableColumns.Contains(columnKey);
	}

	public object? GetPropertyValue(string columnKey)
	{
		if (columnKey == ColumnTypes.Action)
		{
			return ActionId;
		}

		if (columnKey == TimeFormatHelper.StepStartTimeColumnKey)
		{
			return StepStartTime;
		}

		var columnId = new PropertyId(columnKey);
		return CurrentStep.Properties.TryGetValue(columnId, out var propertyValue) ? propertyValue.Value : null;
	}

	public void SetPropertyValue(string columnKey, string? value)
	{
		if (columnKey == ColumnTypes.Action)
		{
			if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var actionId))
			{
				return;
			}

			if (actionId == CurrentStep.ActionKey)
			{
				return;
			}

			ActionChanged?.Invoke(actionId);
			return;
		}

		var currentValue = GetPropertyValue(columnKey)?.ToString();
		if (string.Equals(currentValue, value, StringComparison.Ordinal))
		{
			return;
		}

		if (TryBuildSelectorEdit(columnKey, value, out var selectorEdit))
		{
			SelectorValueChanged?.Invoke(selectorEdit);
			return;
		}

		PropertyValueChanged?.Invoke(columnKey, value);
	}

	/// <summary>
	/// Assigns a new <see cref="InapplicableColumns"/> set only when the result differs, because the OneWay cell
	/// binding re-fires only on a reference change. An unchanged result raises nothing.
	/// </summary>
	public void RecomputeInapplicableColumns()
	{
		var recomputed = BuildInapplicableColumns(_action, CurrentStep, _recipeMetadataRegistry);
		if (InapplicableColumns.SetEquals(recomputed))
		{
			return;
		}

		InapplicableColumns = recomputed;
	}

	/// <summary>
	/// Replaces <see cref="ChangedColumns"/> with a fresh set built from <paramref name="keys"/>.
	/// Like <see cref="InapplicableColumns"/>, the OneWay cell binding only re-fires on a reference
	/// change, so every mutator assigns a NEW set instance rather than mutating in place.
	/// </summary>
	public void MarkChanged(IEnumerable<string> keys)
	{
		ChangedColumns = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
	}

	public void ApplyChangedDelta(IReadOnlyCollection<string> add, IReadOnlyCollection<string> remove)
	{
		var next = new HashSet<string>(ChangedColumns, StringComparer.OrdinalIgnoreCase);
		next.UnionWith(add);
		next.ExceptWith(remove);
		ChangedColumns = next;
	}

	public void ClearChanged(string columnKey)
	{
		if (!ChangedColumns.Contains(columnKey))
		{
			return;
		}

		var next = new HashSet<string>(ChangedColumns, StringComparer.OrdinalIgnoreCase);
		next.Remove(columnKey);
		ChangedColumns = next;
	}

	public void ClearAllChanged()
	{
		if (ChangedColumns.Count == 0)
		{
			return;
		}

		ChangedColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
	}

	public bool IsChanged(string columnKey)
	{
		return ChangedColumns.Contains(columnKey);
	}

	/// <summary>
	/// Keys of <paramref name="newStep"/> whose value differs from <paramref name="previousStep"/>'s;
	/// a key the previous step lacks counts as empty. The single marking comparison.
	/// </summary>
	public static IReadOnlyList<string> ChangedValueKeys(Step previousStep, Step newStep)
	{
		var changedKeys = new List<string>();
		foreach (var (key, value) in newStep.Properties)
		{
			var previousValue = previousStep.Properties.GetValueOrDefault(key, _emptyValue);
			if (!previousValue.Equals(value))
			{
				changedKeys.Add(key.Value);
			}
		}

		return changedKeys;
	}

	private bool TryBuildSelectorEdit(string columnKey, string? value, out SelectorEdit selectorEdit)
	{
		selectorEdit = default!;

		if (!IsSelectorColumn(columnKey))
		{
			return false;
		}

		if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var selectorId))
		{
			return false;
		}

		var oldActive = ActiveColumnSetResolver.Resolve(_action, CurrentStep);
		var candidateStep = CurrentStep.WithProperty(columnKey, PropertyValue.FromInt(selectorId));
		var newActive = ActiveColumnSetResolver.Resolve(_action, candidateStep);

		var columnsToDrop = new List<string>();
		var columnsToSeed = new List<string>();

		foreach (var property in _action.Properties)
		{
			var key = property.Key;
			var wasActive = oldActive.Contains(key);
			var nowActive = newActive.Contains(key);

			if (wasActive && !nowActive)
			{
				columnsToDrop.Add(key);
			}
			else if (!wasActive && nowActive)
			{
				columnsToSeed.Add(key);
			}
			else if (wasActive && nowActive && property.BranchVariants is { Count: > 0 })
			{
				var oldVariant = EffectiveActionPropertyResolver.Resolve(property, CurrentStep.Properties).Variant;
				var newVariant = EffectiveActionPropertyResolver.Resolve(property, candidateStep.Properties).Variant;
				if (!ReferenceEquals(oldVariant, newVariant))
				{
					columnsToSeed.Add(key);
				}
			}
		}

		selectorEdit = new SelectorEdit(
			columnKey,
			selectorId.ToString(CultureInfo.InvariantCulture),
			columnsToDrop,
			columnsToSeed);
		return true;
	}

	private bool IsSelectorColumn(string columnKey)
	{
		foreach (var property in _action.Properties)
		{
			if (HasSelectorCondition(property.Activation, columnKey))
			{
				return true;
			}

			if (property.BranchVariants is null)
			{
				continue;
			}

			foreach (var variant in property.BranchVariants)
			{
				if (HasSelectorCondition(variant.Path, columnKey))
				{
					return true;
				}
			}
		}

		return false;
	}

	private static bool HasSelectorCondition(IReadOnlyList<ActivationCondition>? conditions, string columnKey)
	{
		if (conditions is null)
		{
			return false;
		}

		foreach (var condition in conditions)
		{
			if (string.Equals(condition.SelectorKey, columnKey, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}

		return false;
	}

	public static IReadOnlySet<string> BuildInapplicableColumns(
		ActionDefinition action,
		Step step,
		RecipeMetadataRegistry recipeMetadataRegistry)
	{
		var activeColumnKeys = ActiveColumnSetResolver.Resolve(action, step);
		var inapplicable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var column in recipeMetadataRegistry.GetAllColumns())
		{
			if (CellStateResolver.IsInapplicable(column, activeColumnKeys))
			{
				inapplicable.Add(column.Key);
			}
		}

		return inapplicable;
	}
}
