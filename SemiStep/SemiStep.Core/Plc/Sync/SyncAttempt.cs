namespace SemiStep.Core.Plc.Sync;

/// <summary>One debounced sync attempt: its cancellation, its write source and the recipe version it took.</summary>
internal sealed class SyncAttempt : IDisposable
{
	private readonly CancellationTokenSource _source = new();

	public SyncAttempt(TimeSpan delay)
	{
		Delay = delay;
		Token = _source.Token;
	}

	public TimeSpan Delay { get; }

	/// <summary>Read at construction, so the attempt still holds it after a pause retired and disposed the source.</summary>
	public CancellationToken Token { get; }

	// The members below are guarded by the coordinator state lock. The sync pool task writes them; the UI caller,
	// the S7 connection callback and the execution monitor poll read them or set the run-ended flag. WriteToken is the
	// exception: the sync pool task reads it outside the lock, after it wrote it under the lock on the same task.
	public bool IsRecipeConsumed { get; private set; }

	public long RecipeVersion { get; private set; }

	public bool HasRunEnded { get; private set; }

	public CancellationTokenSource? WriteSource { get; private set; }

	public CancellationToken WriteToken { get; private set; }

	public void ConsumeRecipe(long recipeVersion)
	{
		RecipeVersion = recipeVersion;
		IsRecipeConsumed = true;
	}

	public void MarkRunEnded()
	{
		HasRunEnded = true;
	}

	/// <summary>The write runs on its own token, so a reset or a dispose inside its bound never tears the transaction.</summary>
	public void OpenWriteSource()
	{
		WriteSource = new CancellationTokenSource();
		WriteToken = WriteSource.Token;
	}

	public void Cancel()
	{
		_source.Cancel();
	}

	public void Retire()
	{
		_source.Cancel();
		_source.Dispose();
	}

	public void Dispose()
	{
		_source.Dispose();
	}
}
