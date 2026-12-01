using Microsoft.Extensions.Logging;

using SemiStep.Core.Plc.State;

namespace SemiStep.Core.Plc.S7;

/// <summary>Delivers connection state changes to their subscribers one at a time, in the order they were queued.</summary>
internal sealed class ConnectionStateChangeQueue(ILogger logger)
{
	private readonly ILogger _logger = logger;

	// The UI connect/disconnect path and the keep-alive, poll and reconnect loops (thread pool) all queue and
	// deliver. Lock order: S7Service._stateLock, then _queueLock. Subscribers run with neither lock held, so a
	// subscriber may block or change the state again without a deadlock.
	private readonly Lock _queueLock = new();
	private readonly Queue<(PlcConnectionState State, Action<PlcConnectionState> Subscribers)> _pending = new();
	private bool _isDelivering;

	/// <summary>Called under S7Service._stateLock, so the queue order is the order the state changed.</summary>
	public void Enqueue(PlcConnectionState state, Action<PlcConnectionState>? subscribers)
	{
		if (subscribers is null)
		{
			return;
		}

		lock (_queueLock)
		{
			_pending.Enqueue((state, subscribers));
		}
	}

	/// <summary>
	/// Returns at once when another call is delivering; that call delivers the queued change too. A state change can
	/// therefore be in effect before its subscribers see it.
	/// </summary>
	public void Deliver()
	{
		lock (_queueLock)
		{
			if (_isDelivering)
			{
				return;
			}

			_isDelivering = true;
		}

		while (TryTakeNext(out var change))
		{
			foreach (var subscriber in Delegate.EnumerateInvocationList(change.Subscribers))
			{
				Notify(subscriber, change.State);
			}
		}
	}

	/// <summary>The raiser is not the subscriber's caller, so a subscriber failure is logged rather than thrown.</summary>
	private void Notify(Action<PlcConnectionState> subscriber, PlcConnectionState state)
	{
		try
		{
			subscriber(state);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "A PLC connection state subscriber failed on {State}", state);
		}
	}

	private bool TryTakeNext(out (PlcConnectionState State, Action<PlcConnectionState> Subscribers) change)
	{
		lock (_queueLock)
		{
			if (_pending.TryDequeue(out change))
			{
				return true;
			}

			_isDelivering = false;
			return false;
		}
	}
}
