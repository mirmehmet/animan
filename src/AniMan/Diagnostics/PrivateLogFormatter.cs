using System.Globalization;
using System.IO;
using Serilog.Events;
using Serilog.Formatting;
using Serilog.Formatting.Display;
using Serilog.Parsing;

namespace AniMan.Diagnostics;

/// <summary>Only diagnostic fields go to disk. Exception messages, stacks and third-party
/// message templates can contain file paths, HTTP requests or SQL parameters.</summary>
internal sealed class PrivateLogFormatter : ITextFormatter
{
    private static readonly MessageTemplate External = new MessageTemplateParser().Parse("External component event");
    private static readonly MessageTemplateTextFormatter Line = new(
        "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] [{SourceContext:l}] {Message:lj}{Failure:l}{NewLine}",
        CultureInfo.InvariantCulture);

    public void Format(LogEvent logEvent, TextWriter output)
    {
        var source = (logEvent.Properties.GetValueOrDefault("SourceContext") as ScalarValue)?.Value as string;
        bool app = source is not null && source.StartsWith("AniMan.", StringComparison.Ordinal)
            && source.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '+');
        var safe = new LogEvent(logEvent.Timestamp, logEvent.Level, null,
            app ? logEvent.MessageTemplate : External, []);
        safe.AddPropertyIfAbsent(new("SourceContext", new ScalarValue(app ? source : "External")));
        safe.AddPropertyIfAbsent(new("Failure", new ScalarValue(logEvent.Exception is { } ex
            ? $" ({ex.GetType().Name})" : "")));

        if (app)
        {
            foreach (var (key, value) in logEvent.Properties)
            {
                // A structured property can also be an arbitrary object or an ambient scope.
                bool diagnostic = value is ScalarValue { Value: bool or Enum or int or long or double or decimal }
                    && !key.EndsWith("Id", StringComparison.OrdinalIgnoreCase);
                safe.AddPropertyIfAbsent(new(key, diagnostic ? value : new ScalarValue("[redacted]")));
            }
        }

        Line.Format(safe, output);
    }
}
