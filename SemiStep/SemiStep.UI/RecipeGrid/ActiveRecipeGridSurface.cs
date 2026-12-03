using System.Reactive;
using System.Reactive.Linq;

using ReactiveUI;

using SemiStep.Core.Configuration;
using SemiStep.Core.Recipes;

using SemiStep.UI.RecipeGrid.Transposed;

namespace SemiStep.UI.RecipeGrid;

/// <summary>
/// Delegating router over the two orientation surfaces and the single owner of the orientation choice. Only the
/// active surface holds rows; a flip rebuilds the incoming one. Interface consumers survive flips because every
/// member tracks the active surface and the observables re-subscribe across swaps.
/// </summary>
public class ActiveRecipeGridSurface : ReactiveObject, IRecipeGridSurface
{
	private readonly ObservableAsPropertyHelper<bool> _isRecipeEmpty;
	private GridOrientation _orientation;

	public ActiveRecipeGridSurface(
		CanonicalRecipeGridSurface canonicalSurface,
		TransposedRecipeGridSurface transposedSurface,
		GridStyleOptions gridStyle)
	{
		CanonicalSurface = canonicalSurface;
		TransposedSurface = transposedSurface;
		_orientation = gridStyle.Orientation;

		SelectionRequests = FromActive(surface => surface.SelectionRequests);

		CanDeleteStep = FromActive(surface => surface.CanDeleteStep)
			.DistinctUntilChanged();

		EditorMustClose = FromActive(surface => surface.EditorMustClose);

		_isRecipeEmpty = this
			.WhenAnyValue(x => x.Orientation)
			.Select(orientation => orientation == GridOrientation.ColumnsAsSteps
				? transposedSurface.WhenAnyValue(surface => surface.IsRecipeEmpty)
				: canonicalSurface.WhenAnyValue(surface => surface.IsRecipeEmpty))
			.Switch()
			.ToProperty(this, x => x.IsRecipeEmpty);

		HasChangedMarks = FromActive(surface => surface.HasChangedMarks)
			.DistinctUntilChanged();
	}

	public CanonicalRecipeGridSurface CanonicalSurface { get; }

	public TransposedRecipeGridSurface TransposedSurface { get; }

	public GridOrientation Orientation
	{
		get => _orientation;
		private set => this.RaiseAndSetIfChanged(ref _orientation, value);
	}

	public IObservable<int?> SelectionRequests { get; }

	public IObservable<bool> CanDeleteStep { get; }

	public IObservable<Unit> EditorMustClose { get; }

	public IObservable<bool> HasChangedMarks { get; }

	public int StepCount => ActiveSurface.StepCount;

	/// <summary>The active surface's <see cref="RecipeGridSurfaceBase{TItem}.IsRecipeEmpty"/>; drives the empty-recipe hint.</summary>
	public bool IsRecipeEmpty => _isRecipeEmpty.Value;

	public bool IsReadOnly => ActiveSurface.IsReadOnly;

	public IReadOnlyList<int> SelectedStepIndices => ActiveSurface.SelectedStepIndices;

	public int SelectedStepIndex => ActiveSurface.SelectedStepIndex;

	private IOrientationGridSurface ActiveSurface => SurfaceFor(Orientation);

	// The view commits its open editor synchronously, so the edit and its mutation land on the outgoing rows, which
	// then capture the marks. The selection is read before the release: the outgoing view clears it with the rows.
	// A failed build of the incoming rows brings the outgoing surface back and rethrows to the command's reporter.
	public void ToggleOrientation()
	{
		var nextOrientation = Orientation == GridOrientation.RowsAsSteps
			? GridOrientation.ColumnsAsSteps
			: GridOrientation.RowsAsSteps;
		var outgoing = ActiveSurface;
		var incoming = SurfaceFor(nextOrientation);

		outgoing.RequestEditorClose();
		var selection = outgoing.SelectedStepIndices;
		outgoing.Deactivate();
		try
		{
			incoming.Activate();
		}
		catch (UnknownActionKeyException)
		{
			outgoing.Activate();
			outgoing.UpdateSelection(selection);
			throw;
		}

		incoming.UpdateSelection(selection);
		Orientation = nextOrientation;
	}

	public void Initialize()
	{
		ActiveSurface.Activate();
	}

	public void UpdateSelection(IReadOnlyList<int> stepIndices)
	{
		ActiveSurface.UpdateSelection(stepIndices);
	}

	public void RequestSelection(int? stepIndex)
	{
		ActiveSurface.RequestSelection(stepIndex);
	}

	public IReadOnlyList<Step> CollectSelectedSteps()
	{
		return ActiveSurface.CollectSelectedSteps();
	}

	public void ClearAllChangedMarks()
	{
		ActiveSurface.ClearAllChangedMarks();
	}

	// The concrete surfaces are container-owned singletons; the container disposes them.
	public void Dispose()
	{
		_isRecipeEmpty.Dispose();
		GC.SuppressFinalize(this);
	}

	private IObservable<T> FromActive<T>(Func<IRecipeGridSurface, IObservable<T>> select)
	{
		return this
			.WhenAnyValue(x => x.Orientation)
			.Select(orientation => select(SurfaceFor(orientation)))
			.Switch();
	}

	private IOrientationGridSurface SurfaceFor(GridOrientation orientation)
	{
		return orientation == GridOrientation.ColumnsAsSteps
			? TransposedSurface
			: CanonicalSurface;
	}
}
