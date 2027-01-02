using System.Formats.Asn1;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using TopFeed.Sources.ActiveDirectory;

namespace TopFeed.Integration.Tests;

/// <summary>
/// Stands in for a domain controller: LDAP over TLS with the parts of Active Directory that a sign-in needs. It accepts a
/// sign-in without a password as anonymous, answers wrong passwords with the codes of Active Directory and works out groups
/// in groups, as the real one does. Every sign-in is kept, so a test can say which password went where.
/// </summary>
internal sealed class DirectoryStandIn : IAsyncDisposable
{
    public const string BaseDn = "DC=corp,DC=example,DC=ch";
    public const string Service = "svc-topfeed@corp.example.ch";
    public const string ServicePassword = "the service password";
    private const string DomainSid = "S-1-5-21-1000-2000-3000";

    public sealed class Entry
    {
        public string Dn { get; init; } = "";
        public Dictionary<string, List<byte[]>> Attributes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? Password { get; set; }
        /// <summary>The code Active Directory gives after the right password, e.g. 532 for an expired one.</summary>
        public string? Refusal { get; set; }
        public string Sid => AdConvert.Sid(Attributes["objectSid"][0])!;
        public void Set(string name, params string[] values) => Attributes[name] = [.. values.Select(Encoding.UTF8.GetBytes)];
    }

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2 _certificate;
    private readonly bool _startTls;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Entry> _entries = [];
    private int _rid = 1100;

    /// <summary>False: the account of TopFeed may not read tokenGroups, as with hardened permissions.</summary>
    public bool TokenGroups { get; set; } = true;
    public List<(string Name, string Password)> Binds { get; } = [];
    public int Searches;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public DirectoryStandIn(TestCa ca, bool startTls = false, string name = "localhost")
    {
        (_certificate, _startTls) = (ca.IssueServer(name), startTls);
        AddUser("svc-topfeed", "TopFeed service", ServicePassword);
        _listener.Start();
        _ = Task.Run(AcceptAsync);
    }

    public Entry AddUser(string sam, string name, string password, bool upn = true)
    {
        var e = Add($"CN={name},OU=People,{BaseDn}", "person", ["top", "person", "organizationalPerson", "user"], sam, name);
        e.Set("displayName", name);
        e.Set("userAccountControl", "512");
        e.Set("primaryGroupID", "513");
        if (upn) e.Set("userPrincipalName", sam + "@corp.example.ch");
        e.Password = password;
        return e;
    }

    public Entry AddGroup(string name, params Entry[] members)
    {
        var e = Add($"CN={name},OU=Groups,{BaseDn}", "group", ["top", "group"], name, name);
        e.Set("groupType", "-2147483646");
        e.Set("member", [.. members.Select(m => m.Dn)]);
        return e;
    }

    private Entry Add(string dn, string category, string[] classes, string sam, string name)
    {
        var e = new Entry { Dn = dn };
        e.Set("objectCategory", category);
        e.Set("objectClass", classes);
        e.Set("sAMAccountName", sam);
        e.Set("cn", name);
        e.Attributes["objectSid"] = [AdConvert.SidBytes($"{DomainSid}-{_rid++}")!];
        lock (_entries) _entries.Add(e);
        return e;
    }

    private async Task AcceptAsync()
    {
        try { while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token)); }
        catch (Exception) when (_stop.IsCancellationRequested) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            Stream stream = client.GetStream();
            if (!_startTls) stream = await EncryptAsync(stream);
            string? who = null;
            while (await ReadAsync(stream) is { } message)
            {
                var body = new AsnReader(message, AsnEncodingRules.BER).ReadSequence();
                body.TryReadInt32(out var id);
                var tag = body.PeekTag();
                switch (tag.TagValue)
                {
                    case 0:
                        var bind = body.ReadSequence(tag);
                        bind.ReadInteger();
                        var name = Encoding.UTF8.GetString(bind.ReadOctetString());
                        var password = Encoding.UTF8.GetString(bind.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 0)));
                        var refusal = Bind(name, password);
                        who = refusal is null && password.Length > 0 ? name : null;
                        await WriteAsync(stream, id, w => Result(w, 1, refusal is null ? 0 : 49, refusal is null ? "" : $"80090308: LdapErr: DSID-0C090569, comment: AcceptSecurityContext error, data {refusal}, v4563"));
                        break;
                    case 3:
                        await SearchAsync(stream, id, body.ReadSequence(tag), Controls(body), who is not null);
                        break;
                    case 23:
                        await WriteAsync(stream, id, w => Result(w, 24, 0, ""));
                        stream = await EncryptAsync(stream);
                        break;
                    default: return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or System.Security.Authentication.AuthenticationException or SocketException) { }
    }

    private async Task<Stream> EncryptAsync(Stream inner)
    {
        var tls = new SslStream(inner);
        await tls.AuthenticateAsServerAsync(_certificate);
        return tls;
    }

    private string? Bind(string name, string password)
    {
        lock (Binds) Binds.Add((name, password));
        if (password.Length == 0) return null; // anonymous, as the protocol says
        Entry? e;
        lock (_entries) e = _entries.FirstOrDefault(x => Same(x.Dn, name) || (x.Attributes.TryGetValue("userPrincipalName", out var u) && Same(Encoding.UTF8.GetString(u[0]), name)));
        return e is null || e.Password != password ? "52e" : e.Refusal;
    }

    private async Task SearchAsync(Stream stream, int id, AsnReader request, (int Size, string Cookie) page, bool signedIn)
    {
        Interlocked.Increment(ref Searches);
        if (!signedIn) { await WriteAsync(stream, id, w => Result(w, 5, 1, "000004DC: LdapErr: DSID-0C0907E9, comment: In order to perform this operation a successful bind must be completed")); return; }
        var baseDn = Encoding.UTF8.GetString(request.ReadOctetString());
        var scope = (int)request.ReadEnumeratedBytes().Span[0];
        request.ReadEnumeratedBytes();
        request.ReadInteger();
        request.ReadInteger();
        request.ReadBoolean();
        var filter = Filter(request);
        var wanted = new List<string>();
        for (var list = request.ReadSequence(); list.HasData;) wanted.Add(Encoding.UTF8.GetString(list.ReadOctetString()));
        List<Entry> found;
        lock (_entries) found = [.. _entries.Where(e => (scope == 0 ? Same(e.Dn, baseDn) : e.Dn.EndsWith(baseDn, StringComparison.OrdinalIgnoreCase)) && filter(e))];
        var from = page.Cookie.Length > 0 ? int.Parse(page.Cookie, CultureInfo.InvariantCulture) : 0;
        var rest = found.Skip(from).ToList();
        var now = page.Size > 0 ? rest.Take(page.Size).ToList() : rest;
        foreach (var e in now)
            await WriteAsync(stream, id, w =>
            {
                using (w.PushSequence(new Asn1Tag(TagClass.Application, 4)))
                {
                    w.WriteOctetString(Encoding.UTF8.GetBytes(e.Dn));
                    using (w.PushSequence())
                        foreach (var name in wanted)
                            if (Values(e, name) is { Count: > 0 } values)
                                using (w.PushSequence())
                                {
                                    w.WriteOctetString(Encoding.UTF8.GetBytes(name));
                                    using (w.PushSetOf()) foreach (var v in values) w.WriteOctetString(v);
                                }
                }
            });
        var next = now.Count < rest.Count ? (from + now.Count).ToString(CultureInfo.InvariantCulture) : "";
        await WriteAsync(stream, id, w => Result(w, 5, 0, ""), page.Size > 0 ? next : null);
    }

    private List<byte[]>? Values(Entry e, string name)
    {
        if (!Same(name, "tokenGroups")) return e.Attributes.GetValueOrDefault(name);
        return TokenGroups ? [.. GroupsOf(e).Select(g => g.Attributes["objectSid"][0]), AdConvert.SidBytes($"{DomainSid}-513")!] : null;
    }

    private List<Entry> GroupsOf(Entry e)
    {
        var all = new List<Entry>();
        void Up(string dn)
        {
            foreach (var g in _entries.Where(x => x.Attributes.TryGetValue("member", out var m) && m.Any(v => Same(Encoding.UTF8.GetString(v), dn))))
                if (!all.Contains(g)) { all.Add(g); Up(g.Dn); }
        }
        lock (_entries) Up(e.Dn);
        return all;
    }

    private static (int, string) Controls(AsnReader message)
    {
        if (!message.HasData) return (0, "");
        for (var list = message.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0)); list.HasData;)
        {
            var control = list.ReadSequence();
            if (Encoding.UTF8.GetString(control.ReadOctetString()) != "1.2.840.113556.1.4.319") continue;
            if (control.PeekTag().HasSameClassAndValue(Asn1Tag.Boolean)) control.ReadBoolean();
            var value = new AsnReader(control.ReadOctetString(), AsnEncodingRules.BER).ReadSequence();
            value.TryReadInt32(out var size);
            return (size, Encoding.UTF8.GetString(value.ReadOctetString()));
        }
        return (0, "");
    }

    private Func<Entry, bool> Filter(AsnReader r)
    {
        var tag = r.PeekTag();
        switch (tag.TagValue)
        {
            case 0 or 1:
                var parts = new List<Func<Entry, bool>>();
                for (var list = r.ReadSetOf(tag); list.HasData;) parts.Add(Filter(list));
                return tag.TagValue == 0 ? e => parts.All(p => p(e)) : e => parts.Any(p => p(e));
            case 3:
                var equal = r.ReadSequence(tag);
                var (name, value) = (Encoding.UTF8.GetString(equal.ReadOctetString()), equal.ReadOctetString());
                return e => Values(e, name)?.Any(v => v.SequenceEqual(value) || (!Same(name, "objectSid") && Same(Encoding.UTF8.GetString(v), Encoding.UTF8.GetString(value)))) == true;
            case 4:
                var sub = r.ReadSequence(tag);
                var type = Encoding.UTF8.GetString(sub.ReadOctetString());
                var any = new List<string>();
                for (var list = sub.ReadSequence(); list.HasData;) any.Add(Encoding.UTF8.GetString(list.ReadOctetString(list.PeekTag())));
                return e => Values(e, type)?.Any(v => any.All(a => Encoding.UTF8.GetString(v).Contains(a, StringComparison.OrdinalIgnoreCase))) == true;
            case 7:
                var present = Encoding.UTF8.GetString(r.ReadOctetString(tag));
                return e => Same(present, "objectClass") || Values(e, present) is not null;
            case 9:
                var ext = r.ReadSequence(tag);
                var rule = Encoding.UTF8.GetString(ext.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 1)));
                var attribute = Encoding.UTF8.GetString(ext.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 2)));
                var match = Encoding.UTF8.GetString(ext.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 3)));
                if (rule == "1.2.840.113556.1.4.803") return e => Values(e, attribute) is { } v && (uint.Parse(match, CultureInfo.InvariantCulture) & unchecked((uint)int.Parse(Encoding.UTF8.GetString(v[0]), CultureInfo.InvariantCulture))) != 0;
                if (rule == "1.2.840.113556.1.4.1941" && Same(attribute, "member")) return e => _entries.FirstOrDefault(x => Same(x.Dn, match)) is { } m && GroupsOf(m).Contains(e);
                throw new InvalidOperationException("Unknown rule " + rule);
            default: throw new InvalidOperationException("Unknown filter " + tag);
        }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void Result(AsnWriter w, int kind, int code, string message)
    {
        using (w.PushSequence(new Asn1Tag(TagClass.Application, kind)))
        {
            w.WriteEncodedValue([0x0A, 0x01, (byte)code]);
            w.WriteOctetString([]);
            w.WriteOctetString(Encoding.UTF8.GetBytes(message));
        }
    }

    private static async Task WriteAsync(Stream stream, int id, Action<AsnWriter> body, string? cookie = null)
    {
        var w = new AsnWriter(AsnEncodingRules.BER);
        using (w.PushSequence())
        {
            w.WriteInteger(id);
            body(w);
            if (cookie is not null)
                using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0)))
                using (w.PushSequence())
                {
                    w.WriteOctetString("1.2.840.113556.1.4.319"u8);
                    var value = new AsnWriter(AsnEncodingRules.BER);
                    using (value.PushSequence())
                    {
                        value.WriteInteger(0);
                        value.WriteOctetString(Encoding.UTF8.GetBytes(cookie));
                    }
                    w.WriteOctetString(value.Encode());
                }
        }
        await stream.WriteAsync(w.Encode());
        await stream.FlushAsync();
    }

    /// <summary>One LDAP message: a sequence with its length in front.</summary>
    private static async Task<byte[]?> ReadAsync(Stream stream)
    {
        var head = new byte[6];
        if (await stream.ReadAtLeastAsync(head.AsMemory(0, 2), 2, throwOnEndOfStream: false) < 2) return null;
        var (length, used) = ((int)head[1], 2);
        if (length >= 0x80)
        {
            var count = length & 0x7F;
            await stream.ReadExactlyAsync(head.AsMemory(2, count));
            (length, used) = (0, 2 + count);
            for (var i = 0; i < count; i++) length = (length << 8) | head[2 + i];
        }
        var message = new byte[used + length];
        head.AsSpan(0, used).CopyTo(message);
        await stream.ReadExactlyAsync(message.AsMemory(used));
        return message;
    }

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        _certificate.Dispose();
        return ValueTask.CompletedTask;
    }
}
