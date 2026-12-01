using System.Reactive.Linq;

using ReactiveUI;

using SemiStep.Core.Plc;

namespace SemiStep.UI.Coordinator;

/// <summary>The recipe is editable while the PLC runs no recipe; emits on the UI thread, replays the latest.</summary>
public sealed class RecipeEditGate : IDisposable
{
	private readonly IDisposable _canEditRecipeConnection;

	public RecipeEditGate(PlcLifecycleManager plc)
	{
		var canEditConnectable = plc.ExecutionState
			.ObserveOn(RxSchedulers.MainThreadScheduler)
			.Select(info => !info.RecipeActive)
			.StartWith(!plc.IsRecipeActive)
			.DistinctUntilChanged()
			.Replay(1);
		_canEditRecipeConnection = canEditConnectable.Connect();
		CanEditRecipe = canEditConnectable;
	}

	public IObservable<bool> CanEditRecipe { get; }

	public void Dispose()
	{
		_canEditRecipeConnection.Dispose();
	}
}
