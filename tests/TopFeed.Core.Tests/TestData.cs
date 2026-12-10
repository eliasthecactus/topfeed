using TopFeed.Core.Matching;
using TopFeed.Core.Model;

namespace TopFeed.Core.Tests;

internal static class T
{
    public static readonly DateTimeOffset Now = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    public static SourceRecord Rec(SourceKind src, string id, Action<RecBuilder>? b = null)
    {
        var rb = new RecBuilder(src, id);
        b?.Invoke(rb);
        return rb.Build();
    }

    public static DeviceSnapshot Dev(Guid id, Func<DeviceSnapshot, DeviceSnapshot>? f = null)
    {
        var d = new DeviceSnapshot { DeviceId = id, LastStrongSeen = Now.AddDays(-1) };
        return f is null ? d : f(d);
    }

    public static MatchContext Ctx(Guid? current = null, bool reval = false, DateTimeOffset? firstSeen = null) =>
        new() { Now = Now, CurrentDeviceId = current, NeedsRevalidation = reval, RecordFirstSeen = firstSeen ?? Now.AddDays(-1) };
}

internal sealed class RecBuilder(SourceKind src, string id)
{
    private Identifiers _ids = new();
    private readonly Dictionary<string, FieldValue> _fields = new();
    private readonly List<NetworkAdapter> _adapters = [];
    private DateTimeOffset? _lastSeen = T.Now.AddHours(-2);
    private Ownership _own = Ownership.Corporate;
    private string? _parent;
    private SoftwareReport? _sw;

    public RecBuilder Ids(Func<Identifiers, Identifiers> f) { _ids = f(_ids); return this; }
    public RecBuilder Serial(string s, string? manufacturer = "HP") { _ids = _ids with { Serial = s, Manufacturer = manufacturer }; return this; }
    public RecBuilder Host(string h) { _ids = _ids with { Hostname = h }; return this; }
    public RecBuilder F(string k, string? v, DateTimeOffset? at = null) { _fields[k] = new FieldValue(v, at); return this; }
    public RecBuilder Mac(string mac, AdapterType t = AdapterType.Ethernet, BusType bus = BusType.Pci, bool physical = true)
    { _adapters.Add(new NetworkAdapter(mac, t, bus, physical)); return this; }
    public RecBuilder Seen(DateTimeOffset? at) { _lastSeen = at; return this; }
    public RecBuilder Own(Ownership o) { _own = o; return this; }
    public RecBuilder Parent(string p) { _parent = p; return this; }
    public RecBuilder Software(params SoftwareItem[] items) { _sw = new SoftwareReport(items, true); return this; }

    public SourceRecord Build() => new()
    {
        Source = src, RecordId = id, IntegrationId = src.ToString(), LastSeen = _lastSeen, Ids = _ids, Fields = _fields,
        Adapters = _adapters, Ownership = _own, ParentRecordId = _parent, Software = _sw,
    };
}
