using System.Reactive;
#if DEBUG
using System.Diagnostics;
#endif

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using ReactiveUI.Builder;

using SemiStep.UI.Localization;
using SemiStep.UI.MessageService;

using SerilogLog = Serilog.Log;

namespace SemiStep.UI.Logging;

internal static class GlobalExceptionBackstop
{
	internal static string RecoverableUserMessage => Resources.UnexpectedErrorMessage;

	// The builder handler must be set before the first ReactiveCommand is built, and Install runs once, so it
	// has no guard. See docs/architecture/error-reporting.md "Global backstop".
	public static void Install(IReactiveUIBuilder builder, IServiceProvider provider)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentNullException.ThrowIfNull(provider);

		var logger = ResolveLogger(provider);

		builder.WithExceptionHandler(CreateRecoverableExceptionHandler(provider, logger));

		TaskScheduler.UnobservedTaskException += (_, args) =>
		{
			LogUnobserved(logger, args.Exception);
			args.SetObserved();
		};

		AppDomain.CurrentDomain.UnhandledException += (_, args) =>
		{
			if (args.ExceptionObject is Exception exception)
			{
				LogFatal(logger, exception);
			}
			else
			{
				logger.LogCritical(
					"Unhandled non-exception object is terminating the process: {ExceptionObject}",
					args.ExceptionObject);
			}

			// Flush so the fatal stack reaches the log file before the process dies. AsTask:
			// blocking GetResult directly on an incomplete ValueTask is invalid (CA2012).
			SerilogLog.CloseAndFlushAsync().AsTask().GetAwaiter().GetResult();
		};
	}

	internal static IObserver<Exception> CreateRecoverableExceptionHandler(IServiceProvider provider)
	{
		ArgumentNullException.ThrowIfNull(provider);

		return CreateRecoverableExceptionHandler(provider, ResolveLogger(provider));
	}

	private static IObserver<Exception> CreateRecoverableExceptionHandler(IServiceProvider provider, ILogger logger)
	{
		// Resolve the panel lazily at fire time: resolving it eagerly would construct MessagePanelViewModel
		// and its ToggleCommand before the backstop is in place, defeating the purpose.
		return Observer.Create<Exception>(exception =>
		{
			try
			{
				ReportRecoverable(provider.GetRequiredService<MessagePanelViewModel>(), logger, exception);
#if DEBUG
				if (Debugger.IsAttached)
				{
					Debugger.Break();
				}
#endif
			}
			catch (Exception handlerFailure)
			{
				// Terminal handler: a throw here would crash the app and defeat keep-alive.
				logger.LogError(handlerFailure, "The global backstop handler itself threw");
			}
		});
	}

	// GlobalExceptionBackstop is a static type, so ILogger<T> cannot target it; build the same category
	// name through the factory instead.
	private static ILogger ResolveLogger(IServiceProvider provider)
	{
		return provider.GetRequiredService<ILoggerFactory>()
			.CreateLogger(typeof(GlobalExceptionBackstop).FullName!);
	}

	internal static void ReportRecoverable(MessagePanelViewModel panel, ILogger logger, Exception exception)
	{
		ArgumentNullException.ThrowIfNull(panel);
		ArgumentNullException.ThrowIfNull(logger);
		ArgumentNullException.ThrowIfNull(exception);

		logger.LogError(exception, "Unhandled exception reached the global backstop");
		panel.ReportError(RecoverableUserMessage);
	}

	internal static void LogUnobserved(ILogger logger, Exception exception)
	{
		ArgumentNullException.ThrowIfNull(logger);
		ArgumentNullException.ThrowIfNull(exception);

		logger.LogError(exception, "Unobserved task exception reached the global backstop");
	}

	internal static void LogFatal(ILogger logger, Exception exception)
	{
		ArgumentNullException.ThrowIfNull(logger);
		ArgumentNullException.ThrowIfNull(exception);

		logger.LogCritical(exception, "Unhandled exception is terminating the process");
	}
}
