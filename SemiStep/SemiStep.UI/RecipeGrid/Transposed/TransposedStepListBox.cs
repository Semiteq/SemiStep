using Avalonia.Controls;

namespace SemiStep.UI.RecipeGrid.Transposed;

/// <summary>
/// A <see cref="ListBox"/> that recycles each container's child in place. Its overrides are coupled to the Avalonia
/// version in <c>AvaloniaVersionGuardTests</c>; see docs/architecture/recipe-grid-surface.md.
/// </summary>
public sealed class TransposedStepListBox : ListBox
{
	// Keep ListBox: the subtype would lose the Semi.Avalonia template and the ListBox selectors of
	// TransposedGridStyles.axaml. See recipe-grid-surface.md "Transposed container overrides".
	protected override Type StyleKeyOverride => typeof(ListBox);

	// Do not call base: it nulls Content and ContentTemplate and destroys the recycled child. The unguarded clear
	// relies on the panel unmapping first. See recipe-grid-surface.md "Transposed container overrides".
	protected override void ClearContainerForItemOverride(Control element)
	{
		element.ClearValue(ListBoxItem.IsSelectedProperty);
	}

	// Set Content before base: base uses SetIfUnset and would keep a recycled container's old column. See
	// recipe-grid-surface.md "Transposed container overrides".
	protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
	{
		if (container is ContentControl contentControl && contentControl.IsSet(ContentControl.ContentProperty))
		{
			contentControl.SetCurrentValue(ContentControl.ContentProperty, item);
		}

		base.PrepareContainerForItemOverride(container, item, index);
	}
}
