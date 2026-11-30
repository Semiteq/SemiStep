using System.Reactive.Concurrency;
using System.Reactive.Linq;

using FluentResults;

using Microsoft.Extensions.Logging;

using ReactiveUI;

using SemiStep.Core.Plc;
using SemiStep.Core.Recipes;

using SemiStep.UI.Coordinator;
using SemiStep.UI.RecipeFile;

namespace SemiStep.UI.Plc;

/// <summary>
/// The conflict answer "load from the PLC": the unsaved-changes prompt, then the read again and the take under the
/// busy look. <see cref="IsReading"/> is the busy look and the link slot's reading state.
/// </summary>
public sealed class PlcRecipeTake(
	RecipeCoordinator coordinator,
	RecipeFileViewModel recipeFile,
	IScheduler scheduler,
	ILogger logger) : ReactiveObject
{
	internal static readonly TimeSpan ReadBound = TimeSpan.FromSeconds(10);

	private readonly RecipeCoordinator _coordinator = coordinator;
	private readonly RecipeFileViewModel _recipeFile = recipeFile;
	private readonly IScheduler _scheduler = scheduler;
	private readonly ILogger _logger = logger;

	public bool IsReading
	{
		get;
		private set => this.RaiseAndSetIfChanged(ref field, value);
	}

	/// <summary>
	/// Returns false when the operator went back to the conflict dialog: Cancel in the prompt, or a save that failed
	/// or was cancelled. Otherwise the conflict has ended, a stale one included.
	/// </summary>
	public async Task<bool> RunAsync(long comparisonId)
	{
		while (true)
		{
			var screenRecipe = _coordinator.CurrentRecipe;
			var mayDropScreen = await _recipeFile.ConfirmDiscardAsync();
			if (!_coordinator.IsConflictCurrent(comparisonId))
			{
				_logger.LogInformation("The PLC conflict went stale during the take prompt; the take is abandoned");
				return true;
			}

			if (!mayDropScreen)
			{
				return false;
			}

			await _coordinator.WaitForTakesAllowedAsync();
			if (!_coordinator.IsConflictCurrent(comparisonId))
			{
				_logger.LogInformation("The PLC conflict went stale during a save; the take is abandoned");
				return true;
			}

			if (TakeOutcome(await ReadAndTakeAsync(comparisonId, screenRecipe)) != PlcTakeOutcome.ScreenChanged)
			{
				return true;
			}

			_logger.LogInformation("The screen recipe changed during the PLC take read; asking again");
		}
	}

	private async Task<Result<PlcTakeOutcome>> ReadAndTakeAsync(long comparisonId, Recipe screenRecipe)
	{
		IsReading = true;
		try
		{
			var read = await ReadBoundedAsync();
			return _coordinator.TakeConflictRecipe(comparisonId, screenRecipe, read);
		}
		finally
		{
			IsReading = false;
		}
	}

	/// <summary>The UI stops waiting at the bound whether or not the read honours the cancellation.</summary>
	private async Task<Result<Recipe>> ReadBoundedAsync()
	{
		try
		{
			return await Observable.FromAsync(_coordinator.ReadRecipeForTakeAsync)
				.Timeout(ReadBound, _scheduler);
		}
		catch (TimeoutException)
		{
			_logger.LogWarning("The PLC recipe read for the take passed {Bound}", ReadBound);
			return Result.Fail<Recipe>("The PLC recipe read passed its bound");
		}
	}

	private static PlcTakeOutcome TakeOutcome(Result<PlcTakeOutcome> result)
	{
		return result.IsSuccess ? result.Value : PlcTakeOutcome.NotReplaced;
	}
}
