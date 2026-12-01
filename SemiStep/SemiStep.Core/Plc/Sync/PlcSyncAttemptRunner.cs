using FluentResults;

using Microsoft.Extensions.Logging;

using SemiStep.Core.Plc.S7.Protocol;
using SemiStep.Core.Recipes;

namespace SemiStep.Core.Plc.Sync;

/// <summary>
/// Runs one sync attempt on the pool: debounce, pre-check, write. It reaches the state only through the coordinator,
/// which drops the outcome of a stale attempt.
/// </summary>
// Logs under the coordinator category, the log source docs/readme.md quotes.
internal sealed class PlcSyncAttemptRunner(
	PlcSyncCoordinator coordinator,
	PlcSyncExecutor executor,
	ILogger<PlcSyncCoordinator> logger)
{
	public async Task RunAsync(SyncAttempt attempt)
	{
		try
		{
			await Task.Delay(attempt.Delay, attempt.Token);
			await SyncPendingRecipeAsync(attempt);
		}
		catch (OperationCanceledException)
		{
		}
		catch (Exception ex)
		{
			logger.LogError(ex, "Unhandled exception in sync task");
			ApplyFailure(attempt, new PlcCommandFailedError().CausedBy(ex));
		}
		finally
		{
			coordinator.EndAttempt(attempt);
		}
	}

	private async Task SyncPendingRecipeAsync(SyncAttempt attempt)
	{
		var recipeToSync = coordinator.ConsumePendingRecipe(attempt);
		if (recipeToSync is null)
		{
			return;
		}

		var precheck = await executor.CheckCanSyncAsync(attempt.Token);
		if (precheck is SyncPrecheckOutcome.Failed { Error: RecipeActiveError recipeActive })
		{
			coordinator.ApplyOutcome(attempt, state => state.ParkUntilRunEnd(attempt, recipeToSync, recipeActive));
			return;
		}

		if (precheck is SyncPrecheckOutcome.Failed failed)
		{
			ApplyFailure(attempt, failed.Error);
			return;
		}

		if (precheck is not SyncPrecheckOutcome.Ready)
		{
			coordinator.ApplyOutcome(attempt, state => state.ReportNotConnected());
			return;
		}

		var isWriting = coordinator.ApplyOutcome(attempt, state => state.BeginWrite(attempt));
		if (isWriting)
		{
			await WriteAndApplyAsync(attempt, recipeToSync);
		}
	}

	private async Task WriteAndApplyAsync(SyncAttempt attempt, Recipe recipe)
	{
		Result writeResult;
		try
		{
			writeResult = await executor.WriteAsync(recipe, attempt.WriteToken);
		}
		catch (OperationCanceledException)
		{
			logger.LogWarning("Recipe write was cancelled; the PLC may hold an uncommitted recipe");
			throw;
		}
		finally
		{
			coordinator.ReleaseWriteSource(attempt);
		}

		if (writeResult.IsSuccess)
		{
			coordinator.ApplyOutcome(attempt, state => state.CompleteWrite(attempt));
			return;
		}

		var isCurrent = ApplyFailure(attempt, writeResult.Errors[0]);
		if (!isCurrent)
		{
			logger.LogWarning(
				"Recipe write failed and its outcome was dropped as stale; the PLC may hold an uncommitted recipe");
		}
		else if (writeResult.HasError<NotConnectedError>())
		{
			logger.LogWarning(
				"Recipe write failed: not connected to PLC; the PLC may hold an uncommitted recipe");
		}
	}

	private bool ApplyFailure(SyncAttempt attempt, IError fault)
	{
		return coordinator.ApplyOutcome(attempt, state => state.Fail(fault));
	}
}
