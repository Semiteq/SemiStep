using Microsoft.Extensions.Logging;

using SemiStep.UI.Localization;

namespace SemiStep.UI.MessageService;

internal static class ExceptionReporter
{
	public static void ReportAndLog(MessagePanelViewModel panel, ILogger logger, LocalizedText context, Exception exception)
	{
		logger.LogError(exception, "{Context}", context.Invariant);
		panel.ReportError($"{context.Localized}: {exception.Message}");
	}

	/// <summary>
	/// A throw inside a subscription's onNext body is not routed to onError: Rx disposes the subscription and
	/// rethrows. Wrapping the body contains it on the same report and log path.
	/// </summary>
	public static void Guard(MessagePanelViewModel panel, ILogger logger, LocalizedText context, Action body)
	{
		try
		{
			body();
		}
		catch (Exception ex)
		{
			ReportAndLog(panel, logger, context, ex);
		}
	}
}
