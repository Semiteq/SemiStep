using System.Text;

using Avalonia.Logging;

using Xunit.Sdk;

namespace SemiStep.Tests.UI.Helpers;

// Captures Avalonia binding errors for the scope and restores the previous Logger.Sink, null included.
// Logger.Sink is one global slot; assembly parallelization is off, so capture and restore cannot leak.
public sealed class BindingErrorGuard : IDisposable
{
	private readonly ILogSink? _previousSink;
	private readonly List<CapturedLogEvent> _events = [];
	private bool _disposed;

	public BindingErrorGuard()
	{
		_previousSink = Logger.Sink;
		Logger.Sink = new CollectingSink(_events);
	}

	public IReadOnlyList<string> BindingErrors =>
		[.. _events.Where(static logEvent => logEvent.Area == LogArea.Binding).Select(static logEvent => logEvent.Message)];

	public int BindingErrorCount => BindingErrors.Count;

	public void AssertNoBindingErrors()
	{
		var bindingErrors = BindingErrors;
		if (bindingErrors.Count == 0)
		{
			return;
		}

		var details = string.Join(Environment.NewLine, bindingErrors.Select(static message => "  - " + message));
		throw new XunitException(
			$"Expected zero Avalonia binding errors, but {bindingErrors.Count} were recorded:{Environment.NewLine}{details}");
	}

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		Logger.Sink = _previousSink;
	}

	private static string RenderMessage(string messageTemplate, object?[] propertyValues)
	{
		if (propertyValues.Length == 0)
		{
			return messageTemplate;
		}

		var builder = new StringBuilder(messageTemplate.Length);
		var valueIndex = 0;
		var position = 0;
		while (position < messageTemplate.Length)
		{
			var character = messageTemplate[position];
			if (character == '{')
			{
				var closing = messageTemplate.IndexOf('}', position);
				if (closing > position)
				{
					var value = valueIndex < propertyValues.Length ? propertyValues[valueIndex] : null;
					builder.Append(value?.ToString() ?? "null");
					valueIndex++;
					position = closing + 1;
					continue;
				}
			}

			builder.Append(character);
			position++;
		}

		return builder.ToString();
	}

	public sealed record CapturedLogEvent(string Area, string Message);

	private sealed class CollectingSink(List<CapturedLogEvent> events) : ILogSink
	{
		private readonly List<CapturedLogEvent> _events = events;

		public bool IsEnabled(LogEventLevel level, string area)
		{
			return true;
		}

		public void Log(LogEventLevel level, string area, object? source, string messageTemplate)
		{
			Log(level, area, source, messageTemplate, []);
		}

		public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
		{
			_events.Add(new CapturedLogEvent(area, RenderMessage(messageTemplate, propertyValues)));
		}
	}
}
