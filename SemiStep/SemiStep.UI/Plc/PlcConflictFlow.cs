using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;

using Microsoft.Extensions.Logging;

using ReactiveUI;

using SemiStep.Core.Plc;

using SemiStep.UI.Coordinator;
using SemiStep.UI.Localization;
using SemiStep.UI.MessageService;

namespace SemiStep.UI.Plc;

/// <summary>
/// The conflict dialog flow: shows one conflict at a time, keeps a conflict that arrives during an app flow until the
/// flows end, and closes the dialog when a link drop makes its conflict stale. UI thread only.
/// </summary>
public sealed class PlcConflictFlow : IDisposable
{
	private readonly RecipeCoordinator _coordinator;
	private readonly PlcLifecycleManager _plc;
	private readonly AppFlows _appFlows;
	private readonly PlcRecipeTake _take;
	private readonly MessagePanelViewModel _messagePanel;
	private readonly ILogger _logger;
	private readonly CompositeDisposable _disposables = [];
	private PlcRecipeConflict? _waitingConflict;
	private (long ComparisonId, PlcConflictDialogViewModel Dialog)? _openConflictDialog;

	public PlcConflictFlow(
		RecipeCoordinator coordinator,
		PlcLifecycleManager plc,
		AppFlows appFlows,
		PlcRecipeTake take,
		MessagePanelViewModel messagePanel,
		ILogger logger)
	{
		_coordinator = coordinator;
		_plc = plc;
		_appFlows = appFlows;
		_take = take;
		_messagePanel = messagePanel;
		_logger = logger;
		ResolveConflictInteraction = new Interaction<PlcConflictDialogViewModel, PlcConflictChoice>();

		var handlingFailed = new LocalizedText(nameof(Resources.PlcConflictHandlingFailed));
		_coordinator.PlcRecipeConflictDetected
			.Subscribe(
				conflict => Guarded(handlingFailed, () => _ = HandleConflictAsync(conflict)),
				ex => ExceptionReporter.ReportAndLog(_messagePanel, _logger, handlingFailed, ex))
			.DisposeWith(_disposables);

		_coordinator.PlcConflictOpenChanges
			.Where(isOpen => !isOpen)
			.Subscribe(
				_ => Guarded(handlingFailed, WithdrawStaleConflictDialog),
				ex => ExceptionReporter.ReportAndLog(_messagePanel, _logger, handlingFailed, ex))
			.DisposeWith(_disposables);

		_appFlows.Idle += OnAppFlowsIdle;
		Disposable.Create(() => _appFlows.Idle -= OnAppFlowsIdle).DisposeWith(_disposables);
	}

	internal Interaction<PlcConflictDialogViewModel, PlcConflictChoice> ResolveConflictInteraction { get; }

	public void Dispose()
	{
		_disposables.Dispose();
	}

	/// <summary>
	/// A conflict that arrives during an app flow waits for the flow to end. Closing the dialog without a choice, or
	/// failing to show it, turns sync off, and a throw during the take counts as a dialog not shown. Cancel in the take
	/// prompt shows the dialog again. A link drop closes the dialog and leaves the conflict to the next comparison.
	/// </summary>
	private async Task HandleConflictAsync(PlcRecipeConflict conflict)
	{
		if (!_appFlows.IsIdle)
		{
			_logger.LogInformation("PLC conflict {ComparisonId} waits for the app flow to end", conflict.ComparisonId);
			_waitingConflict = conflict;
			return;
		}

		using var flow = _appFlows.Begin();
		PlcConflictAnswer answer;
		try
		{
			PlcConflictChoice choice;
			do
			{
				choice = await ShowConflictDialogAsync(conflict);
			}
			while (choice == PlcConflictChoice.LoadFromPlc && !await _take.RunAsync(conflict.ComparisonId));

			if (choice is PlcConflictChoice.LoadFromPlc or PlcConflictChoice.LinkLost)
			{
				return;
			}

			answer = choice == PlcConflictChoice.KeepLocal ? PlcConflictAnswer.KeepLocal : PlcConflictAnswer.Dismissed;
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "Unexpected error while showing the PLC conflict dialog or taking the PLC recipe");
			answer = PlcConflictAnswer.DialogShowFailed;
		}

		// The conflict callback runs fire-and-forget, so a throw in the post-dialog resolution would
		// fault the discarded task and surface only through the nondeterministic TaskScheduler hook.
		Guarded(
			new LocalizedText(nameof(Resources.PlcConflictResolutionFailed)),
			() => _coordinator.ResolveConflict(conflict.ComparisonId, answer));
	}

	/// <summary>The dialog shows the step counts of the comparison that found the conflict.</summary>
	private async Task<PlcConflictChoice> ShowConflictDialogAsync(PlcRecipeConflict conflict)
	{
		if (!_plc.IsConflictCurrent(conflict.ComparisonId))
		{
			_logger.LogInformation("PLC conflict {ComparisonId} went stale before its dialog", conflict.ComparisonId);
			return PlcConflictChoice.LinkLost;
		}

		var dialog = new PlcConflictDialogViewModel(conflict.Local.StepCount, conflict.Plc.StepCount);
		_openConflictDialog = (conflict.ComparisonId, dialog);
		try
		{
			using (_appFlows.ShowDialog())
			{
				return await ResolveConflictInteraction.Handle(dialog);
			}
		}
		finally
		{
			_openConflictDialog = null;
		}
	}

	private void WithdrawStaleConflictDialog()
	{
		if (_openConflictDialog is { } open && !_plc.IsConflictCurrent(open.ComparisonId))
		{
			_logger.LogInformation("PLC conflict {ComparisonId} went stale; its dialog closes", open.ComparisonId);
			open.Dialog.Withdraw();
		}
	}

	private void OnAppFlowsIdle()
	{
		if (_waitingConflict is not { } conflict)
		{
			return;
		}

		_waitingConflict = null;
		Guarded(
			new LocalizedText(nameof(Resources.PlcConflictHandlingFailed)),
			() => _coordinator.CompareAgain(conflict.ComparisonId));
	}

	private void Guarded(LocalizedText context, Action body)
	{
		ExceptionReporter.Guard(_messagePanel, _logger, context, body);
	}
}
