using System.Threading.Channels;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Infrastructure.Syslog;

/// <summary>
/// The messages waiting for the syslog server. Anything may add to it at any time and never waits: when the server
/// cannot be reached for long, the oldest messages are dropped (and counted). Has no dependencies, so the database
/// interceptor and the log sink can use it.
/// </summary>
public sealed class SyslogQueue
{
    public const int Capacity = 10_000;
    private readonly Channel<SyslogEvent> _channel;
    private long _dropped;
    // Null until the forwarder has read the settings: until then everything is kept, the forwarder filters it.
    private volatile SyslogConfig? _config;

    public SyslogQueue(TimeProvider? time = null)
    {
        Time = time ?? TimeProvider.System;
        _channel = Channel.CreateBounded<SyslogEvent>(new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
            _ => Interlocked.Increment(ref _dropped));
    }

    internal TimeProvider Time { get; }
    public ChannelReader<SyslogEvent> Reader => _channel.Reader;
    public int Count => _channel.Reader.Count;
    /// <summary>Messages dropped because the queue was full, since the start.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    internal void Apply(SyslogConfig config) => _config = config;

    /// <summary>Whether <paramref name="config"/> sends messages of this kind (and severity, for log entries).</summary>
    public static bool Wants(SyslogConfig config, SyslogKind kind, SyslogSeverity severity = SyslogSeverity.Error) => config.Enabled && kind switch
    {
        SyslogKind.Audit => config.SendAudit,
        SyslogKind.Alert => config.SendAlerts,
        SyslogKind.Log => config.SendLogs && (severity <= SyslogSeverity.Error || config.LogWarnings),
        _ => true,
    };

    public void Add(SyslogEvent e)
    {
        // A change of the syslog settings is kept also while they are off: switching them on is sent to the new server.
        if (_config is { } c && !Wants(c, e.Kind, e.Severity) && !e.IsSyslogChange) return;
        _channel.Writer.TryWrite(e);
    }

    public void Audit(ConfigAuditEntity a) => Add(new SyslogEvent(SyslogKind.Audit, a.At == default ? Time.GetUtcNow() : a.At, SyslogSeverity.Notice,
        $"{a.User} changed {a.Area}: {a.Key}",
        [new("user", a.User), new("area", a.Area), new("key", a.Key), new("old", a.OldValue), new("new", a.NewValue)]));

    /// <param name="resolved">False: raised (also again); true: resolved.</param>
    public void Alert(AlertEntity a, bool resolved) => Add(new SyslogEvent(SyslogKind.Alert, Time.GetUtcNow(),
        resolved ? SyslogSeverity.Informational : SyslogSeverity.Warning,
        resolved ? $"Resolved: {a.Title}" : a.Title,
        [new("event", resolved ? "resolved" : "raised"), new("type", a.Type), new("key", a.DedupKey), new("device", a.DeviceId?.ToString()),
         new("count", a.OccurrenceCount.ToString(System.Globalization.CultureInfo.InvariantCulture)), new("details", a.Details)]));

    public void Log(SyslogSeverity severity, string category, string text, Exception? exception) => Add(new SyslogEvent(SyslogKind.Log, Time.GetUtcNow(), severity,
        exception is null ? text : $"{text}: {exception.GetType().Name}: {exception.Message}",
        [new("category", category), new("exception", exception?.GetType().FullName)]));
}
