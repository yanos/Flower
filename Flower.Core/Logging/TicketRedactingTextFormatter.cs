using System.IO;

using Serilog.Events;
using Serilog.Formatting;
using Serilog.Formatting.Display;

namespace Flower.Logging;

// Scrub after rendering: this also covers literal message text, structured
// URL properties, and exception messages/stacks without changing the exception.
public sealed class TicketRedactingTextFormatter(string outputTemplate) : ITextFormatter
{
    private readonly MessageTemplateTextFormatter _inner = new(outputTemplate, null);

    public void Format(LogEvent logEvent, TextWriter output)
    {
        using var rendered = new StringWriter(output.FormatProvider);
        _inner.Format(logEvent, rendered);
        output.Write(LogTicketRedactor.Text(rendered.ToString()));
    }
}
