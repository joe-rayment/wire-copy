// <copyright file="PrivateDocumentRedactingSink.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using Serilog.Configuration;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;
using WireCopy.Infrastructure.Documents;

namespace WireCopy.Infrastructure.Logging;

/// <summary>
/// Stands in front of every log outlet (the log file and the in-app log ring) and keeps
/// private documents out of them (workspace-80vp3). A log event whose text, values or
/// exception mention a document read this session — its path, file name, title or any
/// five consecutive words of it — is replaced by one fixed line saying so. The check costs
/// nothing until a document has been read.
/// </summary>
public sealed class PrivateDocumentRedactingSink : ILogEventSink, IDisposable
{
    private static readonly MessageTemplate WithheldTemplate = new MessageTemplateParser().Parse(PrivateDocuments.Withheld);

    private readonly ILogEventSink _inner;

    public PrivateDocumentRedactingSink(ILogEventSink inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    /// <summary>Puts the sinks configured in <paramref name="outlets"/> behind the redaction.</summary>
    /// <returns>One sink to hand to <c>WriteTo.Sink</c>.</returns>
    public static ILogEventSink Around(Action<LoggerSinkConfiguration> outlets) =>
        LoggerSinkConfiguration.Wrap(inner => new PrivateDocumentRedactingSink(inner), outlets);

    /// <inheritdoc />
    public void Emit(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        if (!PrivateDocuments.AnyMarked || !MentionsDocument(logEvent))
        {
            _inner.Emit(logEvent);
            return;
        }

        var kept = logEvent.Properties
            .Where(p => p.Key == "SourceContext")
            .Select(p => new LogEventProperty(p.Key, p.Value));
        _inner.Emit(new LogEvent(logEvent.Timestamp, logEvent.Level, null, WithheldTemplate, kept));
    }

    /// <inheritdoc />
    public void Dispose() => (_inner as IDisposable)?.Dispose();

    private static bool MentionsDocument(LogEvent logEvent)
    {
        if (PrivateDocuments.Mentions(logEvent.RenderMessage()))
        {
            return true;
        }

        if (logEvent.Exception != null && PrivateDocuments.Mentions(logEvent.Exception.ToString()))
        {
            return true;
        }

        // Values that are not part of the message can still be written by an output template.
        return logEvent.Properties.Any(p => p.Key != "SourceContext" && PrivateDocuments.Mentions(p.Value.ToString()));
    }
}
