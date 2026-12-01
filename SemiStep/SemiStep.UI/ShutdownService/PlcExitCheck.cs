using System.Reactive.Concurrency;
using System.Reactive.Linq;

using Microsoft.Extensions.Logging;

using ReactiveUI;

using SemiStep.Core.Plc.State;
using SemiStep.Core.Plc.Sync;

using SemiStep.UI.Coordinator;
using SemiStep.UI.MessageService;

namespace SemiStep.UI.ShutdownService;

/// <summary>
/// The exit check after the unsaved-changes prompt: while sync is on and the PLC lacks the screen recipe, it sends the
/// recipe under the busy look, or asks whether to close without it. <see cref="IsSending"/> is the busy look and the
/// link slot's sending state. UI thread only.
/// </summary>
public sealed class PlcExitCheck(
	PlcUiAdapter plcUiAdapter,
	AppFlows appFlows,
	IScheduler scheduler,
	ILogger<PlcExitCheck> logger) : ReactiveObject
{
	internal static readonly TimeSpan SendBound = TimeSpan.FromSeconds(5);

	private readonly PlcUiAdapter _plcUiAdapter = plcUiAdapter;
	private readonly AppFlows _appFlows = appFlows;
	private readonly IScheduler _scheduler = scheduler;
	private readonly ILogger _logger = logger;

	public bool IsSending
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	}

	/// <summary>Sync is on and the PLC has not confirmed the screen recipe.</summary>
	public bool IsDue => _plcUiAdapter.IsSyncEnabled && !_plcUiAdapter.IsPlcInSync;

	internal Interaction<PlcExitDialogViewModel, PlcExitChoice> ConfirmCloseInteraction { get; } = new();

	/// <summary>
	/// True when the window may close: no check is due, the send reached the PLC, or the operator chose to close
	/// without it. The exit dialog shows when a write is not allowed or the send failed or passed its bound.
	/// </summary>
	public async Task<bool> MayCloseAsync()
	{
		if (!IsDue)
		{
			return true;
		}

		var isRecipeMayBeIncomplete = false;
		var reason = BlockingReason();
		if (reason is null)
		{
			var send = await SendBoundedAsync();
			if (send is not { } failure)
			{
				return true;
			}

			isRecipeMayBeIncomplete = failure.IsRecipeMayBeIncomplete;
			reason = BlockingReason() ?? failure.Reason;
		}

		using (_appFlows.ShowDialog())
		{
			var dialog = new PlcExitDialogViewModel(reason.Value, isRecipeMayBeIncomplete);
			return await ConfirmCloseInteraction.Handle(dialog) == PlcExitChoice.CloseWithoutWrite;
		}
	}

	/// <summary>The first reason in <see cref="PlcExitReason"/> order that keeps a write from the PLC now.</summary>
	private PlcExitReason? BlockingReason()
	{
		return _plcUiAdapter.PlcSnapshot switch
		{
			{ ConnectionState: not PlcConnectionState.Connected } => PlcExitReason.NoLink,
			_ when _plcUiAdapter.IsPlcConflictOpen => PlcExitReason.Conflict,
			{ IsWritePaused: true } => PlcExitReason.Comparing,
			{ NotWrittenCause: PlcNotWrittenCause.Warnings } => PlcExitReason.Warnings,
			{ NotWrittenCause: PlcNotWrittenCause.RunActive } => PlcExitReason.RunActive,
			_ when _plcUiAdapter.IsRecipeActive => PlcExitReason.RunActive,
			_ => null
		};
	}

	/// <summary>
	/// The UI stops waiting at the bound whether or not the send honours the cancellation. Null on success; a timeout
	/// may have cut a write off, so it counts as a possibly incomplete PLC recipe.
	/// </summary>
	private async Task<SendFailure?> SendBoundedAsync()
	{
		IsSending = true;
		try
		{
			var result = await Observable.FromAsync(_plcUiAdapter.SendRecipeToPlcNowAsync)
				.Timeout(SendBound, _scheduler);
			if (result.IsSuccess)
			{
				return null;
			}

			_logger.LogWarning("The PLC recipe send at exit failed: {Errors}", result.FormatErrors());
			return new SendFailure(
				result.HasError<RecipeActiveError>() ? PlcExitReason.RunActive : PlcExitReason.SendFailed,
				result.Reasons.OfType<PlcRecipeMayBeIncomplete>().Any());
		}
		catch (TimeoutException)
		{
			_logger.LogWarning("The PLC recipe send at exit passed {Bound}", SendBound);
			return new SendFailure(PlcExitReason.SendTimedOut, IsRecipeMayBeIncomplete: true);
		}
		finally
		{
			IsSending = false;
		}
	}

	private readonly record struct SendFailure(PlcExitReason Reason, bool IsRecipeMayBeIncomplete);
}
