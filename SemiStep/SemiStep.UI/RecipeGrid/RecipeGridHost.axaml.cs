using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

using ReactiveUI;

using SemiStep.Core.Configuration;

using SemiStep.UI.RecipeGrid.Transposed;

namespace SemiStep.UI.RecipeGrid;

public partial class RecipeGridHost : UserControl
{
	private readonly IRecipeGridView _canonicalView = new CanonicalRecipeGridView();
	private readonly IRecipeGridView _transposedView = new TransposedRecipeGridView();

	private IDisposable? _orientationSubscription;

	public RecipeGridHost()
	{
		InitializeComponent();
	}

	public IRecipeGridSurface? Surface => DataContext as IRecipeGridSurface;

	public bool IsEditing => ActiveView?.IsEditing ?? false;

	private IRecipeGridView? ActiveView => Content as IRecipeGridView;

	/// <summary>Moves keyboard focus into the shown grid once its layout has run, so arrows work without a click.</summary>
	public void FocusActiveGrid()
	{
		Dispatcher.UIThread.Post(() => ActiveView?.FocusGrid(), DispatcherPriority.Background);
	}

	protected override void OnDataContextChanged(EventArgs e)
	{
		base.OnDataContextChanged(e);

		WireRouter();
	}

	protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
	{
		base.OnAttachedToVisualTree(e);

		if (_orientationSubscription is null)
		{
			WireRouter();
		}
	}

	protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
	{
		base.OnDetachedFromVisualTree(e);

		_orientationSubscription?.Dispose();
		_orientationSubscription = null;
	}

	private void WireRouter()
	{
		_orientationSubscription?.Dispose();
		_orientationSubscription = null;

		if (DataContext is not ActiveRecipeGridSurface router)
		{
			_canonicalView.DataContext = null;
			_transposedView.DataContext = null;
			Content = null;

			return;
		}

		// Each child view's DataContext is set explicitly to its concrete surface: letting the
		// views inherit the router would silently null out ReactiveUserControl<T>.ViewModel,
		// because the router is not assignable to either concrete surface type.
		_canonicalView.DataContext = router.CanonicalSurface;
		_transposedView.DataContext = router.TransposedSurface;

		_orientationSubscription = router
			.WhenAnyValue(x => x.Orientation)
			.Subscribe(ApplyOrientation);
	}

	// The incoming view is kept alive across flips and its selection control still holds the
	// visual selection from before it was flipped away; re-apply the surface's carried-over
	// selection so the highlight matches what Delete/Ctrl+C will act on.
	private void ApplyOrientation(GridOrientation orientation)
	{
		var incomingView = orientation == GridOrientation.ColumnsAsSteps ? _transposedView : _canonicalView;
		Content = incomingView;
		incomingView.SyncSelectionFromSurface();

		FocusActiveGrid();
	}
}
