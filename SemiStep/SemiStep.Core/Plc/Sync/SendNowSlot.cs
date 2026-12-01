using FluentResults;

namespace SemiStep.Core.Plc.Sync;

/// <summary>
/// The one send-now request a write answers. Every member expects the caller to hold the coordinator state lock.
/// </summary>
internal sealed class SendNowSlot
{
	// Guarded by the coordinator state lock; written from the UI caller, the sync pool task and the S7 connection
	// callback.
	private TaskCompletionSource<Result>? _request;
	private bool _isWriteUnfinished;

	public bool IsWaiting => _request is not null;

	/// <summary>A request joins the one already waiting, so one write answers both.</summary>
	public Task<Result> Join(bool isWriteInFlight)
	{
		if (_request is null)
		{
			_request = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
			_isWriteUnfinished = isWriteInFlight;
		}

		return _request.Task;
	}

	public void Drop(Task<Result> request)
	{
		if (ReferenceEquals(_request?.Task, request))
		{
			_request = null;
		}
	}

	public void MarkWriteStarted()
	{
		_isWriteUnfinished |= _request is not null;
	}

	public void MarkWriteFinished()
	{
		_isWriteUnfinished = false;
	}

	public void Complete(Result result)
	{
		var request = _request;
		_request = null;
		request?.TrySetResult(result);
	}

	/// <summary>Carries <see cref="PlcRecipeMayBeIncomplete"/> when a write reached the PLC and did not finish.</summary>
	public void Fail(IError fault)
	{
		var result = Result.Fail(fault);
		Complete(_isWriteUnfinished ? result.WithReason(new PlcRecipeMayBeIncomplete()) : result);
	}
}
