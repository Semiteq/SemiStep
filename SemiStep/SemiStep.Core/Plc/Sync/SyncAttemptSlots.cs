namespace SemiStep.Core.Plc.Sync;

/// <summary>
/// Which attempt is current, which still runs and which writes. A pause retires the current attempt while it may still
/// run and write, so the slots can hold different attempts. Every member expects the coordinator state lock.
/// </summary>
internal sealed class SyncAttemptSlots(Func<SyncAttempt, Task> launchAttempt)
{
	// Guarded by the coordinator state lock, like every property with a private setter; written from the UI caller,
	// the sync pool task, the S7 connection callback and the execution monitor poll.
	private SyncAttempt? _current;
	private SyncAttempt? _running;
	private SyncAttempt? _writing;

	public Task? SyncTask { get; private set; }

	public bool IsRunning => _running is not null;

	public bool IsWriting => _writing is not null;

	/// <summary>
	/// A stale attempt a pause retired may still write, but its outcome never counts, so send-now does not wait for it.
	/// </summary>
	public bool IsCurrentPastDebounce => _current is { IsRecipeConsumed: true } && ReferenceEquals(_running, _current);

	/// <summary>A pause, a reset or a newer debounce makes an attempt stale; the outcome of a stale one never counts.</summary>
	public bool IsCurrent(SyncAttempt attempt)
	{
		return ReferenceEquals(_current, attempt);
	}

	/// <summary>Launches inside the critical section, so <see cref="SyncTask"/> is the newest attempt for every reader.</summary>
	public SyncAttempt? Start(TimeSpan delay)
	{
		var retired = _current;
		var attempt = new SyncAttempt(delay);
		_current = attempt;
		_running = attempt;
		SyncTask = launchAttempt(attempt);

		return retired;
	}

	public SyncAttempt? RetireCurrent()
	{
		var retired = _current;
		_current = null;

		return retired;
	}

	/// <summary>The current attempt reached its outcome; the next edit may start a debounce before its task ends.</summary>
	public void EndCurrentRun()
	{
		_running = null;
	}

	public bool TryEndRun(SyncAttempt attempt)
	{
		if (!ReferenceEquals(_running, attempt))
		{
			return false;
		}

		_running = null;
		return true;
	}

	public bool TryMarkRunEnded()
	{
		_running?.MarkRunEnded();
		return _running is not null;
	}

	public void BeginWrite(SyncAttempt attempt)
	{
		attempt.OpenWriteSource();
		_writing = attempt;
	}

	/// <summary>Bypasses the disposed check, so a source the attempt still owns is disposed after Dispose.</summary>
	public CancellationTokenSource? ReleaseWriteSource(SyncAttempt attempt)
	{
		if (!ReferenceEquals(_writing, attempt))
		{
			return null;
		}

		_writing = null;
		return attempt.WriteSource;
	}

	public CancellationTokenSource? TakeWriteSource()
	{
		var writing = _writing;
		_writing = null;

		return writing?.WriteSource;
	}

	/// <summary>Hands the dispose the current attempt and the task to wait for.</summary>
	public (SyncAttempt? Current, Task? SyncTask) Detach()
	{
		var syncTask = SyncTask;
		SyncTask = null;

		return (_current, syncTask);
	}
}
