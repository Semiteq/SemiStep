using System.Reactive.Linq;
using System.Reactive.Subjects;

using FluentResults;

using SemiStep.Core.Plc.Sync;

namespace SemiStep.Core.Plc;

/// <summary>
/// The comparison bookkeeping under one lock: the sync-on flag and period, the current comparison ID, its offer and
/// the failures in a row. A member named *Locked expects the caller to hold <see cref="Gate"/>.
/// </summary>
internal sealed class PlcComparisonState : IDisposable
{
	internal const int FailedComparisonLimit = 3;

	// Every field below is guarded by Gate. It is taken by the UI thread (sync switch, conflict answers, the
	// reconnect take), the S7 connection callback, and the comparison task and posted turn-offs on the thread pool.
	private bool _isSyncOn;
	private long _syncPeriod;
	private bool _isEnabling;
	private bool _isConnectedDuringEnable;
	private long _lastComparisonId;
	private long _currentComparisonId;
	private bool _isComparisonRunning;
	private int _failedComparisonsInRow;
	private PlcRecipeOffer? _offer;
	private long _takeConvertedToConflictId;
	private bool _disposed;

	// Written under Gate only, so the values reach subscribers in the order the offer changes.
	private readonly BehaviorSubject<bool> _isConflictOpen = new(false);

	public Lock Gate { get; } = new();

	/// <summary>True from a comparison that found a conflict until it is answered or made stale.</summary>
	public bool IsConflictOpen
	{
		get
		{
			lock (Gate)
			{
				return _offer is { IsConflict: true };
			}
		}
	}

	public IObservable<bool> ConflictOpenChanges => _isConflictOpen.AsObservable();

	/// <summary>Starts a sync-on period; <paramref name="turnOnLocked"/> runs under the same lock.</summary>
	public void TurnOn(Action turnOnLocked)
	{
		lock (Gate)
		{
			_syncPeriod++;
			_failedComparisonsInRow = 0;
			InvalidateLocked();
			_isEnabling = true;
			_isConnectedDuringEnable = false;
			_isSyncOn = true;
			turnOnLocked();
		}
	}

	/// <summary>Ends the period and makes every comparison ID stale; <paramref name="turnOffLocked"/> runs under the same lock.</summary>
	public void TurnOff(Action turnOffLocked)
	{
		lock (Gate)
		{
			InvalidateLocked();
			_isSyncOn = false;
			_isEnabling = false;
			_isConnectedDuringEnable = false;
			turnOffLocked();
		}
	}

	/// <summary>
	/// Returns whether the connect raised Connected, so the first comparison is due. A Connected delivered after this
	/// call starts an ordinary comparison instead, which reads the version once more.
	/// </summary>
	public bool EndEnabling()
	{
		lock (Gate)
		{
			var isComparisonDue = _isEnabling && _isConnectedDuringEnable;
			_isEnabling = false;
			_isConnectedDuringEnable = false;

			return isComparisonDue;
		}
	}

	/// <summary>
	/// Null while sync is off. A Connected raised during the enable only marks the first comparison as due: it starts
	/// after the version read.
	/// </summary>
	public long? TryBeginComparison(bool isFromConnectedEvent)
	{
		lock (Gate)
		{
			if (!_isSyncOn)
			{
				return null;
			}

			if (isFromConnectedEvent && _isEnabling)
			{
				_isConnectedDuringEnable = true;
				return null;
			}

			return BeginComparisonLocked();
		}
	}

	/// <summary>
	/// Null unless the conflict of <paramref name="conflictComparisonId"/> is still current; the new comparison makes
	/// it stale, and the pause holds.
	/// </summary>
	public long? TryBeginComparisonAgain(long conflictComparisonId)
	{
		lock (Gate)
		{
			return HasOfferLocked(offer => offer.IsConflict && offer.ComparisonId == conflictComparisonId)
				? BeginComparisonLocked()
				: null;
		}
	}

	/// <summary>
	/// A comparison the drop cuts counts as failed here, whichever of the drop and its failed read comes first: the
	/// read that passed the transport deadline also raises the drop, on another thread.
	/// </summary>
	public SyncTurnOff? LoseLink(Action pauseLocked)
	{
		lock (Gate)
		{
			if (!_isSyncOn)
			{
				return null;
			}

			var isComparisonCut = _isComparisonRunning;
			InvalidateLocked();
			pauseLocked();

			return isComparisonCut ? CountFailureLocked() : null;
		}
	}

	/// <summary>Returns false for a stale failure, which neither closes the link nor counts.</summary>
	public bool TryFail(long comparisonId, out SyncTurnOff? failureCapTurnOff)
	{
		lock (Gate)
		{
			failureCapTurnOff = null;
			if (!IsCurrentLocked(comparisonId) || !_isComparisonRunning)
			{
				return false;
			}

			InvalidateLocked();
			failureCapTurnOff = CountFailureLocked();
			return true;
		}
	}

	public bool TryDecideLocked(long comparisonId)
	{
		if (!IsCurrentLocked(comparisonId) || !_isComparisonRunning)
		{
			return false;
		}

		_isComparisonRunning = false;
		_failedComparisonsInRow = 0;
		return true;
	}

	public bool IsCurrentLocked(long comparisonId)
	{
		return comparisonId != 0 && comparisonId == _currentComparisonId;
	}

	public void OfferLocked(PlcRecipeOffer offer)
	{
		SetOfferLocked(offer);
	}

	/// <summary>The screen changed before the reconnect take, so the same comparison offers a conflict instead.</summary>
	public void ConvertTakeToConflictLocked(PlcRecipeOffer takeOffer)
	{
		SetOfferLocked(takeOffer with { IsConflict = true });
		_takeConvertedToConflictId = takeOffer.ComparisonId;
	}

	public bool WasTakeConvertedToConflict(long comparisonId)
	{
		lock (Gate)
		{
			return comparisonId != 0 && comparisonId == _takeConvertedToConflictId;
		}
	}

	public bool HasOfferLocked(Func<PlcRecipeOffer, bool> matches)
	{
		return _offer is { } offer && IsCurrentLocked(offer.ComparisonId) && matches(offer);
	}

	/// <summary>An offer is taken once; a stale or mismatched request leaves it in place.</summary>
	public PlcRecipeOffer? TakeOfferLocked(Func<PlcRecipeOffer, bool> matches)
	{
		if (_offer is not { } offer || !HasOfferLocked(matches))
		{
			return null;
		}

		SetOfferLocked(null);
		return offer;
	}

	public SyncTurnOff TurnOffLocked(IError reason)
	{
		return new SyncTurnOff(_syncPeriod, reason, IsFailureCap: false);
	}

	/// <summary>
	/// Checked when a posted turn-off runs: it is skipped when sync went off, a newer period started, or a later
	/// comparison decided and reset the failures it counted.
	/// </summary>
	public bool IsDue(SyncTurnOff turnOff)
	{
		lock (Gate)
		{
			return _isSyncOn
				&& turnOff.SyncPeriod == _syncPeriod
				&& (!turnOff.IsFailureCap || _failedComparisonsInRow >= FailedComparisonLimit);
		}
	}

	private SyncTurnOff? CountFailureLocked()
	{
		_failedComparisonsInRow++;
		return _failedComparisonsInRow >= FailedComparisonLimit
			? new SyncTurnOff(_syncPeriod, new ComparisonReadsFailedError(), IsFailureCap: true)
			: null;
	}

	private long BeginComparisonLocked()
	{
		_currentComparisonId = ++_lastComparisonId;
		_isComparisonRunning = true;
		SetOfferLocked(null);

		return _currentComparisonId;
	}

	private void InvalidateLocked()
	{
		_currentComparisonId = 0;
		_isComparisonRunning = false;
		SetOfferLocked(null);
	}

	/// <summary>A comparison task can still answer after the dispose; its offer then reaches nobody.</summary>
	public void Dispose()
	{
		lock (Gate)
		{
			if (_disposed)
			{
				return;
			}

			_disposed = true;
			_isConflictOpen.OnCompleted();
			_isConflictOpen.Dispose();
		}
	}

	private void SetOfferLocked(PlcRecipeOffer? offer)
	{
		var wasConflictOpen = _offer is { IsConflict: true };
		_offer = offer;
		var isConflictOpen = offer is { IsConflict: true };
		if (!_disposed && isConflictOpen != wasConflictOpen)
		{
			_isConflictOpen.OnNext(isConflictOpen);
		}
	}
}
