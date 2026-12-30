using System.IO;
using AniMan.Diagnostics;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace AniMan.ViewModelTests;

public class PrivateLogFormatterTests
{
    private sealed class Sample : ILogEventSink, IDisposable
    {
        private readonly StringWriter _output = new();
        public void Emit(LogEvent logEvent) => new PrivateLogFormatter().Format(logEvent, _output);
        public void Dispose() => _output.Dispose();
        public override string ToString() => _output.ToString();
    }

    [Fact]
    public void AppEvents_KeepDiagnosticsButOmitPrivateValuesAndExceptionText()
    {
        using var sample = new Sample();
        using var log = new LoggerConfiguration().WriteTo.Sink(sample).CreateLogger();
        var error = new IOException(@"C:\Users\PRIVATE\backup.AniMan", new InvalidDataException("PRIVATE note"));
        log.ForContext<PrivateLogFormatterTests>().Error(error,
            "Search {Query} {Url} {Path} {MalId} {@Details} failed with {Status}",
            "PRIVATE query\r\nFake line", "https://example.org/?q=PRIVATE", error.Message, 98765,
            new { Note = "PRIVATE" }, 503);

        var text = sample.ToString();
        text.Should().Contain("[ERR]").And.Contain("Search").And.Contain("503").And.Contain("IOException");
        text.Should().NotContain("PRIVATE").And.NotContain("98765").And.NotContain("Fake line");
        text.TrimEnd().Should().NotContain("\n");
    }

    [Fact]
    public void ProviderEvents_OmitEvenUnstructuredMessagesAndCategories()
    {
        using var sample = new Sample();
        using var log = new LoggerConfiguration().WriteTo.Sink(sample).CreateLogger();
        log.ForContext("SourceContext", "System.Net.Http.PRIVATE")
            .Warning("GET https://example.org/?query=PRIVATE");
        sample.ToString().Should().Contain("[WRN]").And.NotContain("PRIVATE");
    }
}
