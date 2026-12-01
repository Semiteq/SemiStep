using Microsoft.Extensions.Logging;

using SemiStep.UI.Localization;

namespace SemiStep.UI.MessageService;

/// <summary>
/// Guards a polled handler: the first throw of a failing streak is reported and logged, repeats stay silent until the
/// handler succeeds again. Used from one thread, the one the subscription delivers on.
/// </summary>
internal sealed class FaultStreakGuard(MessagePanelViewModel panel, ILogger logger, LocalizedText context)
{
	private bool _isFailing;

	public void Run(Action body)
	{
		try
		{
			body();
			_isFailing = false;
		}
		catch (Exception ex)
		{
			if (!_isFailing)
			{
				_isFailing = true;
				ExceptionReporter.ReportAndLog(panel, logger, context, ex);
			}
		}
	}
}
