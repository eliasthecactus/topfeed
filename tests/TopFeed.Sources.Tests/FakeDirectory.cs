using System.Formats.Asn1;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TopFeed.Sources.Tests;

/// <summary>An object of the directory. Values are texts or bytes.</summary>
internal sealed record DirectoryObject(string Dn, params (string Name, object Value)[] Attributes)
{
    /// <summary>The account may list it but read nothing of it: no filter on a value finds it, and it comes without attributes.</summary>
    public bool Hidden { get; init; }
}

/// <summary>
/// A small LDAP server with bind and paged search, so that the real client library, the real filters and the paging are
/// tested. It answers like a domain controller: a base that does not exist is "no such object", and a page is never longer
/// than <see cref="LongestPage"/>.
/// </summary>
internal sealed class FakeDirectory : IAsyncDisposable
{
    public const int LongestPage = 3;
    private const string Paged = "1.2.840.113556.1.4.319";
    private const int Success = 0, NoSuchObject = 32;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _running;
    private readonly IReadOnlyList<DirectoryObject> _objects;
    /// <summary>A search below this base is never answered with entries but with an error.</summary>
    public string? Broken { get; set; }
    public List<string> Bases { get; } = [];
    public int Port { get; }

    public FakeDirectory(IReadOnlyList<DirectoryObject> objects)
    {
        _objects = objects;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _running = Task.Run(async () =>
        {
            try { while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token)); }
            catch (OperationCanceledException) { }
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _running;
        _stop.Dispose();
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        var received = new List<byte>();
        var buffer = new byte[8192];
        while (true)
        {
            int n;
            try { n = await stream.ReadAsync(buffer, _stop.Token); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { return; }
            if (n == 0) return;
            received.AddRange(buffer.AsSpan(0, n));
            while (AsnDecoder.TryReadEncodedValue(received.ToArray(), AsnEncodingRules.BER, out var _tag, out var start, out var length, out var used))
            {
                var message = received.Take(used).ToArray();
                received.RemoveRange(0, used);
                foreach (var answer in Answer(new AsnReader(message, AsnEncodingRules.BER).ReadSequence())) await stream.WriteAsync(answer);
            }
        }
    }

    private static Asn1Tag Application(int n) => new(TagClass.Application, n, isConstructed: true);
    private static Asn1Tag Context(int n, bool constructed = true) => new(TagClass.ContextSpecific, n, constructed);
    private static string Text(AsnReader r) => Encoding.UTF8.GetString(r.ReadOctetString());

    private IEnumerable<byte[]> Answer(AsnReader message)
    {
        var id = (int)message.ReadInteger();
        var operation = message.PeekTag();
        if (operation.TagValue == 0) { yield return Result(id, 1, Success); yield break; }
        if (operation.TagValue != 3) yield break; // unbind
        var search = message.ReadSequence(Application(3));
        var (size, cookie) = Paging(message);
        var (baseDn, scope) = (Text(search), (int)search.ReadEnumeratedValue<SearchScope>());
        search.ReadEnumeratedValue<SearchScope>();
        search.ReadInteger();
        search.ReadInteger();
        search.ReadBoolean();
        var filter = Filter(search);
        var wanted = new List<string>();
        for (var names = search.ReadSequence(); names.HasData;) wanted.Add(Text(names));
        lock (Bases) Bases.Add(baseDn);

        if (Broken is not null && baseDn.Contains(Broken, StringComparison.OrdinalIgnoreCase)) { yield return Result(id, 5, 51); yield break; } // busy
        if (_objects.All(o => !Same(o.Dn, baseDn))) { yield return Result(id, 5, NoSuchObject); yield break; }
        var found = _objects.Where(o => InScope(o.Dn, baseDn, scope) && filter(o)).ToList();
        var page = size is null ? found : [.. found.Skip(cookie).Take(Math.Min(size.Value, LongestPage))];
        foreach (var o in page) yield return Entry(id, o, wanted);
        var next = cookie + page.Count;
        yield return Result(id, 5, Success, size is null ? null : next < found.Count ? next.ToString() : "");
    }

    private enum SearchScope { Base = 0, One = 1, Sub = 2, Always = 3 }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool InScope(string dn, string baseDn, int scope) => scope switch
    {
        0 => Same(dn, baseDn),
        1 => dn.EndsWith("," + baseDn, StringComparison.OrdinalIgnoreCase) && !dn[..^(baseDn.Length + 1)].Contains(','),
        _ => Same(dn, baseDn) || dn.EndsWith("," + baseDn, StringComparison.OrdinalIgnoreCase),
    };

    private static Func<DirectoryObject, bool> Filter(AsnReader r)
    {
        var tag = r.PeekTag();
        switch (tag.TagValue)
        {
            case 0:
            {
                var all = new List<Func<DirectoryObject, bool>>();
                for (var parts = r.ReadSetOf(skipSortOrderValidation: true, Context(0)); parts.HasData;) all.Add(Filter(parts));
                return o => all.All(f => f(o));
            }
            case 2:
            {
                var inner = Filter(new AsnReader(r.ReadEncodedValue(), AsnEncodingRules.BER).ReadSequence(Context(2)));
                return o => !inner(o);
            }
            case 3:
            {
                var pair = r.ReadSequence(Context(3));
                var (name, value) = (Text(pair), Text(pair));
                return o => !o.Hidden && o.Attributes.Any(a => Same(a.Name, name) && a.Value is string s && Same(s, value));
            }
            case 7:
            {
                var name = Encoding.UTF8.GetString(r.ReadOctetString(Context(7, constructed: false)));
                return o => Same(name, "objectClass") || !o.Hidden && o.Attributes.Any(a => Same(a.Name, name));
            }
            default: throw new NotSupportedException($"filter {tag}");
        }
    }

    private static (int? Size, int Cookie) Paging(AsnReader message)
    {
        if (!message.HasData) return (null, 0);
        for (var controls = message.ReadSequence(Context(0)); controls.HasData;)
        {
            var control = controls.ReadSequence();
            if (Text(control) != Paged) continue;
            if (control.PeekTag().TagValue == (int)UniversalTagNumber.Boolean) control.ReadBoolean();
            var value = new AsnReader(control.ReadOctetString(), AsnEncodingRules.BER).ReadSequence();
            return ((int)value.ReadInteger(), int.TryParse(Text(value), out var cookie) ? cookie : 0);
        }
        return (null, 0);
    }

    private static byte[] Entry(int id, DirectoryObject o, List<string> wanted)
    {
        var w = new AsnWriter(AsnEncodingRules.BER);
        using (w.PushSequence())
        {
            w.WriteInteger(id);
            using (w.PushSequence(Application(4)))
            {
                w.WriteOctetString(Encoding.UTF8.GetBytes(o.Dn));
                using (w.PushSequence())
                    foreach (var g in o.Attributes.Where(a => !o.Hidden && wanted.Any(n => Same(n, a.Name))).GroupBy(a => a.Name))
                        using (w.PushSequence())
                        {
                            w.WriteOctetString(Encoding.UTF8.GetBytes(g.Key));
                            using (w.PushSetOf())
                                foreach (var (_, value) in g) w.WriteOctetString(value as byte[] ?? Encoding.UTF8.GetBytes((string)value));
                        }
            }
        }
        return w.Encode();
    }

    private static byte[] Result(int id, int operation, int code, string? cookie = null)
    {
        var w = new AsnWriter(AsnEncodingRules.BER);
        using (w.PushSequence())
        {
            w.WriteInteger(id);
            using (w.PushSequence(Application(operation)))
            {
                w.WriteEncodedValue([0x0A, 0x01, (byte)code]);
                w.WriteOctetString([]);
                w.WriteOctetString([]);
            }
            if (cookie is not null)
            {
                var value = new AsnWriter(AsnEncodingRules.BER);
                using (value.PushSequence()) { value.WriteInteger(0); value.WriteOctetString(Encoding.UTF8.GetBytes(cookie)); }
                using (w.PushSequence(Context(0)))
                using (w.PushSequence()) { w.WriteOctetString(Encoding.UTF8.GetBytes(Paged)); w.WriteOctetString(value.Encode()); }
            }
        }
        return w.Encode();
    }
}
