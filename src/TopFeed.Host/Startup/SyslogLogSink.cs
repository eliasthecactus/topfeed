using Serilog.Core;
using Serilog.Events;
using TopFeed.Infrastructure.Syslog;

namespace TopFeed.Host.Startup;

/// <summary>Hands errors (and, when chosen, warnings) of TopFeed's log to the syslog queue.</summary>
public sealed class SyslogLogSink(SyslogQueue queue) : ILogEventSink
{
    public void Emit(LogEvent e)
    {
        if (e.Level < LogEventLevel.Warning) return;
        var category = e.Properties.TryGetValue("SourceContext", out var sc) && sc is ScalarValue { Value: string s } ? s : "";
        // The forwarder's own warnings: sending them would loop while the server cannot be reached.
        if (category.StartsWith(typeof(SyslogForwarder).Namespace!, StringComparison.Ordinal)) return;
        var severity = e.Level switch { LogEventLevel.Fatal => SyslogSeverity.Critical, LogEventLevel.Error => SyslogSeverity.Error, _ => SyslogSeverity.Warning };
        queue.Log(severity, category, e.RenderMessage(), e.Exception);
    }
}
