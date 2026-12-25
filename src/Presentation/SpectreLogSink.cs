using ChrManager.Application;
using ChrManager.Presentation.Localization;
using ChrManager.Presentation.Terminal;
using Serilog.Core;
using Serilog.Events;

namespace ChrManager.Presentation;

internal sealed class SpectreLogSink : ILogEventSink
{
	private readonly LocalizationProvider _language;

	public SpectreLogSink (LocalizationProvider language)
	{
		_language = language;
	}

	public void Emit (LogEvent logEvent)
	{
		DiagnosticKind? kind = logEvent.Properties.TryGetValue("Diagnostic", out LogEventPropertyValue? diagnostic) && diagnostic is ScalarValue { Value: DiagnosticKind value } ? value : null;
		object? [] arguments = logEvent.Properties.TryGetValue("Arguments", out LogEventPropertyValue? values) && values is SequenceValue sequence ? sequence.Elements.Select(Unwrap).ToArray() : [];
		string operation = kind?.ToString() ?? "Diagnostic";

		string message;
		if (kind is { } diagnosticKind)
		{
			message = _language.Format(diagnosticKind, arguments);
		}
		else
		{
			message = _language.GetString(StringId.GenericFailure);
		}

		ConsoleLine.Write(ConsoleLine.Format(logEvent.Timestamp, logEvent.Level, operation, message), logEvent.Level);
		bool network = false;

		for (Exception? current = logEvent.Exception; current is not null; current = current.InnerException)
		{
			network |= current is HttpRequestException or HttpIOException;
			string reason;
			if (network && current is IOException)
			{
				reason = _language.GetString(StringId.NetworkFailure);
			}
			else
			{
				reason = _language.Explain(current);
			}

			string details = _language.Format(StringId.ExceptionDetails, current.GetType().Name, reason);
			ConsoleLine.Write(ConsoleLine.Format(logEvent.Timestamp, logEvent.Level, operation, details), logEvent.Level);
			if (current.StackTrace is { } stack)
			{
				ConsoleLine.Write(stack, logEvent.Level);
			}
		}
	}

	private static object? Unwrap (LogEventPropertyValue value) { return (value as ScalarValue)?.Value; }
}
