using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;

using Microsoft.Extensions.Logging;

using ReactiveUI;

using SemiStep.Core.Plc.State;

using SemiStep.UI.Coordinator;
using SemiStep.UI.Localization;
using SemiStep.UI.MessageService;

namespace SemiStep.UI.RecipeGrid;

/// <summary>
/// The only writer of the grid's run state, read by the active surface: derived from the PLC execution stream, the step
/// count and the recipe edits. See docs/architecture/recipe-grid-surface.md.
/// </summary>
public sealed class RecipeRunStateHolder : ReactiveObject, IDisposable
{
	private readonly ObservableAsPropertyHelper<RecipeRunState> _state;
	private readonly CompositeDisposable _disposables = [];

	public RecipeRunStateHolder(
		RecipeCoordinator coordinator,
		PlcUiAdapter plcUiAdapter,
		MessagePanelViewModel messagePanel,
		ILogger<RecipeRunStateHolder> logger)
	{
		var executionUpdates = plcUiAdapter.ExecutionState
			.Select<PlcExecutionInfo, Func<Derivation, Derivation>>(
				info => derivation => derivation.After(
					info,
					coordinator.CurrentRecipe.StepCount,
					() => plcUiAdapter.IsConnected && plcUiAdapter.IsSyncEnabled));

		// A save raises StateRefreshed and keeps the stop marker.
		var edits = Observable
			.FromEvent<MutationSignal>(handler => coordinator.Mutated += handler, handler => coordinator.Mutated -= handler)
			.Where(signal => signal is not MutationSignal.StateRefreshed)
			.Select<MutationSignal, Func<Derivation, Derivation>>(
				_ => derivation => derivation with { State = derivation.State.AfterEdit() });

		_state = executionUpdates
			.Merge(edits)
			.Scan(new Derivation(RecipeRunState.Idle, IsReadingLost: false), (derivation, transition) => transition(derivation))
			.Select(derivation => derivation.State)
			.DistinctUntilChanged()
			.ToProperty(this, x => x.State, RecipeRunState.Idle)
			.DisposeWith(_disposables);

		var context = new LocalizedText(nameof(Resources.ExecutionStateUpdateFailed));
		_state.ThrownExceptions
			.Subscribe(exception => ExceptionReporter.ReportAndLog(messagePanel, logger, context, exception))
			.DisposeWith(_disposables);

		States = this.WhenAnyValue(x => x.State);

		// Pairs start at the state current on subscription, so a late subscriber never reads it as a start.
		RunStarts = States
			.Buffer(2, 1)
			.Where(pair => pair.Count == 2 && !pair[0].IsRunning && pair[1].IsRunning)
			.Select(_ => Unit.Default);
	}

	public RecipeRunState State => _state.Value;

	/// <summary>The current state on subscription, then every change.</summary>
	public IObservable<RecipeRunState> States { get; }

	/// <summary>One signal per run, on its first active emission; never replayed.</summary>
	public IObservable<Unit> RunStarts { get; }

	public void Dispose()
	{
		_disposables.Dispose();
	}

	// Link loss, sync off and every monitor start publish PlcExecutionInfo.Empty, which carries no reading. A run in
	// progress then stays as last seen, so a reconnect to the same run is no run start; a real reading ends the wait.
	private readonly record struct Derivation(RecipeRunState State, bool IsReadingLost)
	{
		public Derivation After(PlcExecutionInfo info, int stepCount, Func<bool> isLinkUp)
		{
			var carriesNoReading = State.IsRunning
				&& info == PlcExecutionInfo.Empty
				&& (IsReadingLost || !isLinkUp());

			return carriesNoReading
				? this with { IsReadingLost = true }
				: new Derivation(State.After(info, stepCount), IsReadingLost: false);
		}
	}
}
