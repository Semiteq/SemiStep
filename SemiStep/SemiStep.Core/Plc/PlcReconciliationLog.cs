using Microsoft.Extensions.Logging;

using SemiStep.Core.Recipes;

namespace SemiStep.Core.Plc;

/// <summary>Writes the one outcome line every reconciliation ends with, at the level its outcome deserves.</summary>
internal sealed class PlcReconciliationLog(ILogger logger)
{
	internal const string OutcomePrefix = "PLC reconciliation outcome ";

	/// <summary>
	/// Used alone where no PLC-side fact was established.
	/// </summary>
	private const string ShortOutcomeTemplate =
		OutcomePrefix + "{Outcome}: local {LocalStepCount} steps (valid {LocalValid})";

	private const string LongOutcomeTemplate =
		ShortOutcomeTemplate
		+ ", PLC {PlcStepCount} steps, committed {Committed}, conflict subscriber {HasConflictSubscriber}";

	private readonly ILogger _logger = logger;

	public static PlcReconciliationResult BuildResult(
		PlcReconciliationOutcome outcome,
		Recipe localRecipe,
		bool localValid,
		int? plcStepCount,
		bool? committed,
		bool hasConflictSubscriber)
	{
		return new PlcReconciliationResult(
			outcome,
			localRecipe.Steps.Count,
			localValid,
			plcStepCount,
			committed,
			hasConflictSubscriber);
	}

	public void Log(PlcReconciliationResult result, Exception? exception = null)
	{
		var level = ResolveOutcomeLevel(result.Outcome);

		if (result.PlcStepCount is null && result.Committed is null)
		{
			_logger.Log(
				level,
				exception,
				ShortOutcomeTemplate,
				result.Outcome,
				result.LocalStepCount,
				result.LocalValid);
			return;
		}

		_logger.Log(
			level,
			exception,
			LongOutcomeTemplate,
			result.Outcome,
			result.LocalStepCount,
			result.LocalValid,
			result.PlcStepCount,
			result.Committed,
			result.HasConflictSubscriber);
	}

	private static LogLevel ResolveOutcomeLevel(PlcReconciliationOutcome outcome)
	{
		return outcome switch
		{
			PlcReconciliationOutcome.AppliedFromPlc => LogLevel.Information,
			PlcReconciliationOutcome.ConflictRaised => LogLevel.Information,
			PlcReconciliationOutcome.PlcEmpty => LogLevel.Information,
			PlcReconciliationOutcome.Identical => LogLevel.Information,
			PlcReconciliationOutcome.Stale => LogLevel.Information,
			PlcReconciliationOutcome.Cancelled => LogLevel.Information,
			PlcReconciliationOutcome.ProtocolVersionMismatch => LogLevel.Warning,
			PlcReconciliationOutcome.ProtocolVersionCheckFailed => LogLevel.Warning,
			PlcReconciliationOutcome.ManagingAreaReadFailed => LogLevel.Warning,
			PlcReconciliationOutcome.NotCommitted => LogLevel.Warning,
			PlcReconciliationOutcome.RecipeReadFailed => LogLevel.Warning,
			PlcReconciliationOutcome.ApplyFromPlcFailed => LogLevel.Warning,
			PlcReconciliationOutcome.TimedOut => LogLevel.Warning,
			PlcReconciliationOutcome.Faulted => LogLevel.Warning,
			_ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unnamed reconciliation outcome")
		};
	}
}
