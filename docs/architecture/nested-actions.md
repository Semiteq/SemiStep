# Nested Actions (Subactions): Reference-Based Depth-N Row Composition

## Overview

A recipe row was composed depth-1: the primary action fully determined which columns
applied to the step, and the **value** chosen in a selector column could not change the
row's composition. Nested actions generalize this to depth-N: a selector column's chosen
value pulls in a referenced **subaction** that contributes more columns, which may itself
carry a further selector, recursively. Inactive columns reuse the existing greyed
"inapplicable" state.

Two or more different subaction branches of one root action can also declare the **same**
column `key` with different `property_type_id` values (branch variants). They resolve to
one shared slot in the column union. The active branch's variant supplies
`property_type_id` (units, `format_kind`, `min`/`max`) and `default_value`, while the column
header (`ui_name` from `columns.yaml`) and the PLC slot stay fixed.

The data model stays flat and cheap. `Step` is unchanged
(`Step(int ActionKey, ImmutableDictionary<PropertyId, PropertyValue>)`), the grid keeps one
global flat column set, and the PLC write path is untouched. The tree lives only in
metadata and is collapsed at config load into derived facts per primary action:

- **Column union** - every column key reachable through `targets`, materialized once per
  `Key` into `ActionDefinition.Properties` in a deterministic order. A branch-variant
  key appears once with `BranchVariants` holding each branch's declaration. This is the
  storage/serialization view that PLC write, CSV, clipboard and import validation iterate.
- **Activation and effective metadata** - which selector values up the chain make a
  column active, and for a branch-variant slot which variant's `PropertyTypeId` and
  `DefaultValue` apply. This is the runtime view, feeding dynamic greying, units/format
  display, validation and selector-change reseeding.

Problem it solves: operator-set values on subaction columns were silently lost on PLC
write/import if those columns were not on the primary action, and selectors could not change
row composition. Concretely, RIE `Травление` with `icp_match = Авто` must hide the ICP
capacitor columns (`icp_load`, `icp_tune`); with `Ручной` they appear with defaults.

## Data model: the tree is metadata, the row stays flat

- **`Step` is flat.** No action path, no per-generation buckets, no nested sub-steps.
- **Grid columns are global and flat.** An Avalonia `DataGrid` cannot have per-row columns;
  one global set is built from the registry once.
- **The tree lives in configuration/metadata only.** A selector column references a subaction
  by id; the subaction is a named, reusable column bundle.
- **At runtime the tree manifests as dynamic applicability and per-variant metadata.** Which
  global columns are active for a row, and which `PropertyTypeId` a shared slot uses, are
  functions of the resolved action plus the current selector values. Inactive columns are
  greyed, non-editable and serialized as `0`/empty when absent from `Step.Properties`.

## Configuration shape

A selector column carries `targets: {selectorValue → actionId}`. The referenced action is a
subaction. Actions and subactions are distinguished by an explicit `role`:

- `role: action` (the default; may be omitted) - a primary action. Appears in the operator
  dropdown. Existing configs carry no `role`, so they default to `action` with zero migration.
- `role: subaction` - reachable only through some column's `targets`. Never appears in the
  dropdown and never enters the registry's runtime action collections.

Targets are stated per column entry within an action, not on the global group. The same group
(`match_mode`) can therefore branch differently per selector (`icp_match` and `rie_match`
target different subactions). Only the value(s) that change composition carry a target; an
unlisted value (e.g. `Авто`) simply pulls in nothing. Two rules apply to `targets` itself:

- every `targets` key must be a key defined in the column's `group_name` group;
- one subaction id cannot be mapped from two different selector values in the same `targets`
  map (`targets: {2: X, 3: X}` fails config load).

To override a property type on one shared column key per branch, declare the same `key` in
different branch subactions with different `property_type_id` values and different selector
values in `targets`. Shipped RIE `pressure_test.yaml` is the reference example:

```yaml
600:
  ui_name: "Тест давления"
  deploy_duration: longlasting
  columns:
    - key: pressure_source
      group_name: pressure_source
      property_type_id: enum
      default_value: "1"
      targets: { 1: 6001, 2: 6002 }
    - { key: step_duration, default_value: "10", property_type_id: time }
    - { key: comment, property_type_id: string }

6001:
  ui_name: "Давление по положению"
  role: subaction
  deploy_duration: longlasting
  columns:
    - { key: pressure_value, default_value: "50", property_type_id: percent }

6002:
  ui_name: "Давление по датчику"
  role: subaction
  deploy_duration: longlasting
  columns:
    - { key: pressure_value, default_value: "1000", property_type_id: pressure_pa }
```

Here `pressure_value` has `property_type_id: percent` (`%`, 0..100, default `50`) when
`pressure_source = 1` and `property_type_id: pressure_pa` (`Па`, 0..200000, default `1000`)
when `pressure_source = 2`. Both map to `system_type: float`, so the slot stays one PLC float.

Sharing is allowed **across distinct roots**: a subaction may be referenced by more than one
primary action, so the reference structure is a DAG, not a strict tree. Each root resolves the
shared subaction independently with its own activation path. Sharing a subaction across two
selector values of **one** selector column is rejected (`targets: {2: X, 3: X}`), and an
unbranched column still resolves to a single activation path within one root.

## Load-time resolver

`ActionTreeResolver` (`SemiStep.Core/Recipes/ActionTreeResolver.cs`) runs over the raw
mapped actions. `ActionTreeValidator.Validate(actions, properties)` runs it at config load,
after `MapToDomain`, with `properties` = `config.Properties`, so a failure reaches the startup
error window (`ConfigFacade` passes `config.Properties`). `RecipeMetadataRegistry` runs
`ActionTreeResolver.Resolve(actions, properties)` again in its constructor with
`config.Properties` to build its own collections. Both `properties` parameters are required.
For every `role: action` root the walk visits each selector column's `targets` transitively
and produces a resolved primary `ActionDefinition`. Subactions are consumed during the walk
and are not part of the output, so they never reach the registry's `_actionsById` /
`_allActions` / `_actionsByName`, the dropdown, or `GetDefaultActionId()`.

The walk produces the union and activation metadata in a single pass:

### Column union (deterministic order, one slot per key)

Columns are spliced in declaration order, depth-first at the selector site: a selector's
subaction columns are inserted immediately after the selector column. `ActionTreeResolver`
tracks key to union index and keeps only the **first DFS occurrence position** for each key.
The first occurrence creates an unbranched resolved slot (`BranchVariants = null`, `Targets =
null`, `Activation` set to its path or `null`). A repeated key is handed to the internal
static `BranchVariantRules.MergeRepeatedColumn`, which compares the candidate's full path
against every existing declaration for that slot (`BranchVariants` if present, otherwise the
outer slot's `Activation`/`PropertyTypeId`/`DefaultValue`).

`BranchVariantRules` applies these rules in order:

1. **Identical path** (`Path` sequences equal): deduplicate only when `PropertyTypeId`,
   `DefaultValue` (ordinal) and `GroupName` all match. A different `PropertyTypeId` fails with
   `conflicting property types`; a different `DefaultValue` or `GroupName` fails with an
   ambiguous-duplicate `default_value`/`group_name` error.
2. **Overlapping paths** (not mutually exclusive, see below): if `PropertyTypeId` differs,
   fail with `conflicting property types` naming both ids. Otherwise fail with a message
   containing `more than one selector condition` and the column key. This check also rejects
   an unconditional root column combined with a branch column of the same key, since an empty
   path overlaps every path.
3. **Mutually exclusive paths**: merge into a variant slot only when all of these hold:
   - candidate and existing slot `GroupName` are both `null` (`group_name` is forbidden on
     shared variant slots);
   - mapped `PropertyType` (`PropertyTypeMapping.FromSystemType(propertyDefinition.SystemType)`)
     of the candidate equals that of the slot and of every already-merged variant (aliases
     with the same mapped `PropertyType` are equivalent);
   - the mapped `PropertyType` is `PropertyType.Float` or `PropertyType.Int` (`string` variants
     and non-numeric types are rejected).

On merge, the slot becomes `existing with { Activation = null, BranchVariants = merged,
Targets = null, GroupName = null }` (group name is already null by rule). `BranchVariants` is
`[outerVariant, candidateVariant]` on first merge and appends on later merges, so a 2- or
3-branch override (and depth-2 path chains) keeps every variant's full `Path`,
`PropertyTypeId` and `DefaultValue`. Outer `PropertyTypeId` and `DefaultValue` keep the first
occurrence's values; outer `PropertyTypeId` is used by `RecipeConverter` only to map the PLC
`SystemType`.

Two paths are **mutually exclusive** iff they share at least one `SelectorKey` with different
`EnablingValue` values (e.g. `(pressure_source, 1)` vs `(pressure_source, 2)`). Otherwise they
overlap: two paths on disjoint selector keys (`(icp_match, 2)` and `(rie_match, 2)`) can both
be true at once and therefore cannot merge into one shared variant slot.

For action `300` the union order is unchanged:

```
... gas flows, gate columns ...,
icp_power, icp_match, icp_load, icp_tune,
rie_power, rie_match, rie_load, rie_tune,
step_duration, comment
```

For RIE action `600` the union order is `pressure_source, pressure_value, step_duration,
comment` (`pressure_value` sits at its first DFS occurrence inside subaction `6001`).

### Per-column activation and effective property metadata

Unbranched columns carry `Activation`, a list of `ActivationCondition(SelectorKey,
EnablingValue)` with one entry per selector on their path from the root (`null` for
always-active columns). A column is active iff every condition holds. Merged variant slots
set `Activation = null` and instead carry `BranchVariants`; such a slot is active iff **any**
variant's full `Path` matches the step's selector values. Branch-only keys declared in only
some branches stay ordinary unbranched slots with their own `Activation` chain and fixed
union PLC slot.

`EffectiveActionPropertyResolver` (`SemiStep.Core/Recipes/EffectiveActionPropertyResolver.cs`,
static, no `Result` wrapper) is the single lookup for effective column state:

- `Resolve(column, properties)` returns `EffectiveActionProperty(IsActive, PropertyTypeId,
  GroupName, DefaultValue, Variant)`. For an unbranched column it evaluates `Activation` with
  integer selector equality and returns the slot's own fields (`Variant = null`). For a
  variant slot it returns the unique matching variant's `PropertyTypeId` and `DefaultValue`
  (with `GroupName` from the slot and `Variant` set to that `ActionPropertyVariant`) or, when
  no variant matches, `IsActive = false`, outer fallback fields and `Variant = null`.
- `GetAllPropertyTypeIds(column)` returns the distinct slot and variant `PropertyTypeId`s for
  width calculation.

Consumers of `EffectiveActionPropertyResolver` and the shared rules:

- `ActiveColumnSetResolver` includes a key iff `Resolve(...).IsActive`; `CellStateResolver`
  greying logic is unchanged.
- `RecipeRowViewModel.IsSelectorColumn` checks both `Activation` and every
  `BranchVariants[*].Path` `SelectorKey`, so a selector that governs only shared variant keys
  still raises `SelectorValueChanged` and triggers a selector edit.
- `StepInitializer.Create` pass 1 seeds only unbranched unconditional columns, then calls the
  internal static `StepInitializer.SeedMissingSelectorDependentColumns(action, properties, registry)`
  fixpoint (at most `action.Properties.Count` snapshot passes). It fills every missing
  selector-dependent active key with its effective `DefaultValue` (or group minimum integer key when `default_value` is
  empty, else zero/empty). The **default branch** at step creation is therefore the selector
  column's `default_value` when declared (RIE `600` sets `"1"`), otherwise the minimum key of
  the selector's group.
- `RecipeSession.UpdateStepForSelectorChange` runs the same `SeedMissingSelectorDependentColumns`
  fixpoint after applying explicit seeds (see "One-undo-unit selector edit").
- `StepMutationValidator.ParseColumnValue` validates value edits against the effective
  `PropertyTypeId` for variant slots and fails an inactive variant slot edit with typed
  `ColumnNotActiveError` (`ReasonLocalizer` localizes it from `.resx`). Non-variant slots keep
  their exact previous behavior.
- `ImportedRecipeValidator` range-validates a present variant slot value against the active
  variant's `PropertyTypeDefinition` when `IsActive`, skips range validation when
  `!IsActive`, and leaves non-variant columns unchanged.

### PLC byte-order and slot invariance

The PLC writes values into fixed slots by `Properties` order. The union after splicing must
reproduce the prior column order byte-for-byte for non-variant actions: for RIE `300`,
`rie_power` stays between the icp-manual splice and `rie_match`, and the gate/flow columns keep
their positions. This is a hard invariant, regression-tested by serializing a fixed `Травление`
step and asserting an identical `PlcRecipeData` slot layout.

`RecipeConverter` is unchanged. It iterates `action.Properties` once per key and maps outer
`PropertyTypeId` `SystemType` to `PropertyType`. Every variant of a shared slot maps to the same
numeric `SystemType`, so a shared key occupies **one** PLC `int` or `float` slot holding the
current value. Inactive branch-only columns absent from `Step.Properties` write `0`/empty into
their reserved slots; the layout never shifts. A PLC-loaded `Step` holds every union key and is
validated against its loaded selector values by `ImportedRecipeValidator` without reseeding.

## Validation rules (config load, hard errors)

`CrossReferenceValidator` (`SemiStep.Core/Configuration/Validation/CrossReferenceValidator.cs`)
checks DTO references and the target graph at load, merging all errors into one `Result`.
`ActionTreeValidator` and `ActionTreeResolver` check per-root resolved unions via
`BranchVariantRules`. Together they enforce:

- every `targets` id resolves to a defined action (dangling target fails);
- every `targets` id points at a `role: subaction` (a target on a `role: action` fails at any
  depth, including a subaction selector targeting a primary action);
- every `role: subaction` is referenced by at least one `targets` (orphan subaction fails);
- no cycle in the reference graph (a cycle reachable from any action fails);
- every `targets` selector key exists in the column's `group_name` group (checked in
  `CrossReferenceValidator.ValidateTargetSelectorValues` when `group_name` and its group
  exist);
- no duplicate target subaction id inside one `targets` map
  (`CrossReferenceValidator.ValidateDuplicateTargetIds` rejects `targets: {2: X, 3: X}` with
  one failure per duplicate id whose message contains `more than one selector condition` and
  lists the target's child column keys);
- `BranchVariantRules` union checks: identical-path duplicates must match
  `PropertyTypeId`/`DefaultValue`/`GroupName`, overlapping non-identical paths are rejected
  (`conflicting property types` takes precedence over the `more than one selector condition`
  message when type ids differ), and merged variants must be non-group, numeric `int`/`float`
  of equal mapped `PropertyType`;
- action ids are unique across files (enforced earlier by the shared merge skeleton
  `MergeSectionLoader`).

Cross-**root** sharing of a subaction remains allowed: each root resolves it independently with
its own paths. Within one root, a subaction referenced by two selector values of the same
selector would give its columns two overlapping paths, which is rejected both by the duplicate
`targets` id check and by path overlap checks. Subaction dropdown membership is also independent
of branches: `role: subaction` actions never appear in `registry.GetAllActions()`.

`role` accepts only `null`/`"action"`/`"subaction"`. Any other string fails mapping at config
load.

## Runtime: dynamic applicability and per-row units/format

`ActiveColumnSetResolver` (`SemiStep.Core/Recipes/Helpers/ActiveColumnSetResolver.cs`) computes a
step's active column set through `EffectiveActionPropertyResolver.Resolve(...).IsActive`.
`CellStateResolver.IsInapplicable` (`SemiStep.Core/Recipes/Helpers/CellStateResolver.cs`) consults
this active set: a cell is inapplicable iff it is not the action column, not read-only, and its key
is not in the active set. Inactive columns reuse the greyed inapplicable palette; no new style.
A branch-only key with no active variant match is absent from the active set and greyed. A shared
variant slot is active whenever one variant path matches.

In the UI, `RecipeRowViewModel.InapplicableColumns` is an observable property. On recompute it is
assigned a **new** `IReadOnlySet<string>` instance so the one-way cell binding re-fires. Selector
edits route through the grid view-model into the batched core mutation.

Per-row unit text and format kind follow the active variant without reopening the editor:

- `RecipeRowViewModel.ColumnUnits` and `ColumnFormatKinds` are notifiable auto-properties
  (`private set`, `this.RaiseAndSetIfChanged`). Non-variant actions reuse the cached
  `_actionMetadata.Units`/`FormatKinds` references and raise nothing extra.
- For actions with variant slots, the row caches effective dictionaries built from copies of
  `_actionMetadata` with variant entries overwritten from the active variant's `Units` and
  `FormatKinds` (`TimeFormatHelper.DefaultFormatKind` fallback). `UpdateStep` assigns
  `CurrentStep` first, replaces both dictionaries only when an active variant reference
  changed (`ReferenceEquals`), and raises `IndexerName` last.
- `ParameterCellViewModel.OnRowPropertyChanged` raises `Units` on `ColumnUnits` and `FormatKind`
  on `ColumnFormatKinds`, so both canonical and transposed views switch unit text (`%` <-> `Па`)
  and value formatting on selector change, undo and redo. Shared key labels (`ui_name`) stay
  static from `columns.yaml` (`"Давление"`).
- Column width stays static worst-case: `ColumnWidthCalculator` uses
  `EffectiveActionPropertyResolver.GetAllPropertyTypeIds` so variant types contribute their
  value and unit-slot width representatives. It never resizes per row.

## One-undo-unit selector edit

The undo boundary is `RecipeSession.Apply`: one call, one undo snapshot. The undo and redo stacks
live in `RecipeHistory` (`SemiStep.Core/Recipes/RecipeHistory.cs`), which `Apply` pushes to.

`RecipeRowViewModel.TryBuildSelectorEdit` builds the `SelectorEdit` diff (signatures unchanged):

- `columnsToDrop`: keys where `wasActive && !nowActive` (deactivated branch-only columns and
  any slot with no active variant);
- `columnsToSeed`: keys where `!wasActive && nowActive`, plus keys with `wasActive &&
  nowActive` and non-empty `BranchVariants` whose resolved `Variant` reference changed between
  `CurrentStep` and `candidateStep` (`ReferenceEquals`).

`RecipeSession.UpdateStepForSelectorChange` validates the selector value, writes it into
`properties` and removes `columnsToDrop`. It then seeds each `columnsToSeed` against the current
accumulated `properties`, reassigning `properties` via `SetItem` on each seed so later seeds see
earlier ones and shared variant keys get the **new** active branch default even when already
present. It next calls `StepInitializer.SeedMissingSelectorDependentColumns` to fill missing
selector-dependent active keys activated by inner selector defaults (depth-N convergence). Only then does it run formula recalc
and one `Apply`.

Consequences:

- Switching RIE `pressure_source` from `1` to `2` overwrites `pressure_value` `50 -> 1000` (`%`
  -> `Па`) and `Ctrl+Z` restores selector `1` and `50` in one step. If an inner selector default
  activates deeper shared or branch-only keys, all seed in the same undo unit.
- Orange marks follow `RecipeRowViewModel.ChangedValueKeys` value equality (rule D7): `50 ->
  1000` marks `pressure_value` orange, while a hypothetical `50 -> 50` value-equal switch still
  updates the unit text (`%` <-> `Па`) **without** an orange mark. The selector cell's own mark is
  cleared.

## Formula guard

`FormulaEvaluator` (`SemiStep.Core/Recipes/Formulas/FormulaEvaluator.cs`) takes the row's active
column set. In `BuildVariableMap`, when a `recalc_order` variable is not in the active set, the
recalc is skipped and the step is returned unchanged, rather than throwing. An active variable that
is absent or non-numeric is still a genuine error and throws. `formula.recalc_order` targets are
validated by `ActionMapper` against root raw `columns` only, and root unconditional columns cannot
be variant slots, so formula targets are never variant slots. `FormulaEvaluator` is unchanged.

## CSV, clipboard and import validation

Consumers iterate resolved `action.Properties` from `RecipeMetadataRegistry`, where union
materialization puts every reachable column key in one place. Subaction keys and shared keys are
handled as follows:

- **CSV (`CsvRowConverter` and `CsvFileSerializer`):** `CsvRowConverter` constructor is
  `(RecipeMetadataRegistry recipeMetadataRegistry, AppConfiguration config)` and looks up
  `actionDef` via `recipeMetadataRegistry.GetAction(actionKey)` (the resolved union), not raw
  `config.Actions`. This fixes the earlier bug where raw root `columns` made CSV import drop
  subaction keys such as RIE `icp_load`/`rie_load`. Column order still comes from
  `config.Columns` with `SaveToCsv` (and `config.Properties` supplies parse types).
  Conversion runs in two passes so CSV field order cannot mislead range validation:
  - Pass 1 parses every non-blank field with `PropertyParser.Parse` and range-checks non-variant
    columns immediately as before. Multi-variant slots are parsed but **not** range-checked in
    Pass 1. Any parse error fails the row as before.
  - Pass 2 builds `candidateStep` and range-checks only multi-variant slots present in it via
    `EffectiveActionPropertyResolver.Resolve` and `effective.PropertyTypeId` when
    `IsActive`, wrapping failures in `AtColumnError`.

  Thus branch-2 `pressure_value = 5000` imports cleanly under selector `2` even though it
  exceeds branch-1 `percent` max `100`, and fails when `pressure_source` is `1`, regardless of
  which field appears first in the row. `AppConfiguration` record shape is unchanged.
- **Import validation (`ImportedRecipeValidator`):** called directly for PLC reads and by
  `RecipeSession.LoadAsCurrentValidated` (CSV open path). Range-validates present variant slots
  against the active variant when `IsActive` and skips range check when `!IsActive`.
- **Clipboard (`ClipboardSerializer`):** unchanged. It parses into step values; the subsequent
  `ImportedRecipeValidator` pass enforces active-branch ranges.
- **PLC (`RecipeConverter`):** unchanged; writes and reads the fixed union slot arrays.

## What stays untouched

- `Step` is flat; the grid keeps one global flat column set.
- `RecipeConverter` production code and the PLC slot layout are unchanged; a shared key keeps
  one fixed numeric slot, and absent branch-only keys write `0`/empty.
- `ClipboardSerializer`, `FormulaEvaluator`, `CellStateResolver`, `TextCellFactory` and
  `ActionColumnMetadata` production code are unchanged.
- The greyed inapplicable palette and the existing `property_field` cell/editor templates are
  reused; no new visual style or controls.

## Acceptance criteria (met)

- RIE `Травление`: `icp_match = Авто` greys `icp_load`/`icp_tune` and drops their values;
  `Ручной` makes them applicable with defaults; `rie_match` is independent.
- RIE `Тест давления` (`600`): dropdown lists `Тест давления` and excludes `6001`/`6002`.
  `pressure_value` resolves to one slot with two `BranchVariants` and one PLC float slot.
  A fresh step defaults to `pressure_source = 1` and `pressure_value = 50` (`%`). Switching to
  `2` sets `pressure_value = 1000` (`Па`) and `Ctrl+Z` restores `1` and `50` in one undo unit.
- CSV roundtrip of branch-2 `pressure_value = 5000` and of RIE `300` manual `icp_load`/`rie_load`
  preserves values and passes `LoadAsCurrentValidated`.
- `Ctrl+Z` after switching to `Авто` restores `Ручной` with the prior load/tune values in one step.
- An inactive branch-only column writes `0`/empty into its fixed PLC slot; non-variant slot
  layouts are unchanged byte-for-byte.
- A depth-2 tree (a subaction carrying its own selector with `targets`) resolves and activates
  along the full condition chain, including variant paths and inner-selector default seeding.
- `GetDefaultActionId()` and the dropdown never surface a subaction.
- Backward compatibility: actions without `targets`/`role` behave exactly as before; the dropdown
  for existing configs is unchanged.
