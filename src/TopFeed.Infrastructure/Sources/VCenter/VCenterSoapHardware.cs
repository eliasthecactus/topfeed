using System.Net;
using System.Security;
using System.Text;
using System.Xml.Linq;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.VCenter;

public sealed record HostHardware(string? Vendor, string? Model, string? Serial, string? Uuid);

/// <summary>
/// Minimal vim25 SOAP client: Login, RetrievePropertiesEx, Logout. For what REST does not expose: the ESXi serial, vendor
/// and model (<c>HostSystem.hardware.systemInfo</c>, only with <c>hostHardwareViaSoap=true</c>) and the notes of the
/// virtual machines (<c>VirtualMachine.config.annotation</c>, only with <c>includeNotes=true</c>).
/// </summary>
internal static class VCenterSoapHardware
{
    private const string SoapAction = "urn:vim25/7.0.3.0";
    private static readonly XNamespace Vim = "urn:vim25";

    public static async Task<IReadOnlyDictionary<string, HostHardware>> FetchAsync(
        HttpClient http, Uri baseUri, string user, string password, IReadOnlyCollection<string> hostMoRefs, CancellationToken ct)
    {
        var result = new Dictionary<string, HostHardware>(StringComparer.Ordinal);
        await RetrieveAsync(http, baseUri, user, password, "HostSystem", ["hardware.systemInfo"], hostMoRefs, doc => Parse(doc, result), ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// The notes of the virtual machines by managed object reference, null for one without notes. A virtual machine that is
    /// missing in the result was deleted meanwhile, or its notes could not be read.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, string?>> NotesAsync(
        HttpClient http, Uri baseUri, string user, string password, IReadOnlyCollection<string> vmMoRefs, CancellationToken ct)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        // With the name, which every virtual machine has: one without notes is in the answer too.
        await RetrieveAsync(http, baseUri, user, password, "VirtualMachine", ["name", NotesPath], vmMoRefs, doc => ParseNotes(doc, result), ct).ConfigureAwait(false);
        return result;
    }

    private const string NotesPath = "config.annotation";

    internal static void ParseNotes(XDocument doc, IDictionary<string, string?> into)
    {
        foreach (var obj in doc.Descendants(Vim + "objects"))
        {
            // The missing set names the properties the user may not read or that vCenter cannot tell at the moment.
            if (obj.Element(Vim + "obj")?.Value is not { } moref || obj.Elements(Vim + "missingSet").Any(m => m.Element(Vim + "path")?.Value is not "name")) continue;
            into[moref] = obj.Elements(Vim + "propSet").FirstOrDefault(p => p.Element(Vim + "name")?.Value == NotesPath)?.Element(Vim + "val")?.Value;
        }
    }

    private static async Task RetrieveAsync(HttpClient http, Uri baseUri, string user, string password, string type, IReadOnlyList<string> paths,
        IReadOnlyCollection<string> moRefs, Action<XDocument> read, CancellationToken ct)
    {
        if (moRefs.Count == 0) return;
        var endpoint = new Uri(baseUri, "sdk");

        var (content, _) = await CallAsync(http, endpoint, null,
            "<RetrieveServiceContent xmlns=\"urn:vim25\"><_this type=\"ServiceInstance\">ServiceInstance</_this></RetrieveServiceContent>", ct).ConfigureAwait(false);
        var sessionManager = content.Descendants(Vim + "sessionManager").FirstOrDefault()?.Value ?? "SessionManager";
        var propertyCollector = content.Descendants(Vim + "propertyCollector").FirstOrDefault()?.Value ?? "propertyCollector";

        var (_, cookie) = await CallAsync(http, endpoint, null,
            $"<Login xmlns=\"urn:vim25\"><_this type=\"SessionManager\">{Esc(sessionManager)}</_this><userName>{Esc(user)}</userName><password>{Esc(password)}</password></Login>", ct).ConfigureAwait(false);
        if (cookie is null) throw new SourceApiException("vCenter SOAP login returned no session cookie.");
        try
        {
            var objects = string.Concat(moRefs.Select(m => $"<objectSet><obj type=\"{type}\">{Esc(m)}</obj></objectSet>"));
            var properties = string.Concat(paths.Select(p => $"<pathSet>{p}</pathSet>"));
            var (doc, _) = await CallAsync(http, endpoint, cookie,
                $"<RetrievePropertiesEx xmlns=\"urn:vim25\"><_this type=\"PropertyCollector\">{Esc(propertyCollector)}</_this><specSet><propSet><type>{type}</type>{properties}</propSet>{objects}<reportMissingObjectsInResults>true</reportMissingObjectsInResults></specSet><options/></RetrievePropertiesEx>", ct).ConfigureAwait(false);
            while (true)
            {
                read(doc);
                var token = doc.Descendants(Vim + "token").FirstOrDefault()?.Value;
                if (string.IsNullOrEmpty(token)) break;
                (doc, _) = await CallAsync(http, endpoint, cookie,
                    $"<ContinueRetrievePropertiesEx xmlns=\"urn:vim25\"><_this type=\"PropertyCollector\">{Esc(propertyCollector)}</_this><token>{Esc(token)}</token></ContinueRetrievePropertiesEx>", ct).ConfigureAwait(false);
            }
        }
        finally
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await CallAsync(http, endpoint, cookie, $"<Logout xmlns=\"urn:vim25\"><_this type=\"SessionManager\">{Esc(sessionManager)}</_this></Logout>", cts.Token).ConfigureAwait(false);
            }
            catch (Exception) { /* session expires on its own */ }
        }
    }

    internal static void Parse(XDocument doc, IDictionary<string, HostHardware> into)
    {
        foreach (var obj in doc.Descendants(Vim + "objects"))
        {
            var moref = obj.Element(Vim + "obj")?.Value;
            var val = obj.Elements(Vim + "propSet").FirstOrDefault(p => p.Element(Vim + "name")?.Value == "hardware.systemInfo")?.Element(Vim + "val");
            if (moref is null || val is null) continue;
            string? Get(string n) => val.Element(Vim + n)?.Value is { Length: > 0 } s ? s.Trim() : null;
            into[moref] = new HostHardware(Get("vendor"), Get("model"), Get("serialNumber"), Get("uuid"));
        }
    }

    private static async Task<(XDocument Doc, string? Cookie)> CallAsync(HttpClient http, Uri endpoint, string? cookie, string body, CancellationToken ct)
    {
        var envelope = $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><soapenv:Envelope xmlns:soapenv=\"http://schemas.xmlsoap.org/soap/envelope/\"><soapenv:Body>{body}</soapenv:Body></soapenv:Envelope>";
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(envelope, Encoding.UTF8, "text/xml") };
        req.Headers.Add("SOAPAction", SoapAction);
        if (cookie is not null) req.Headers.Add("Cookie", cookie);
        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        // Faults are HTTP 500; the fault string can contain the user name, so it is not surfaced.
        if (res.StatusCode != HttpStatusCode.OK) throw new SourceApiException($"vCenter SOAP call failed with HTTP {(int)res.StatusCode}.", res.StatusCode);
        string? newCookie = null;
        if (res.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            newCookie = cookies.Select(c => c.Split(';')[0]).FirstOrDefault(c => c.StartsWith("vmware_soap_session", StringComparison.Ordinal));
        }
        var doc = XDocument.Parse(await HttpSend.ReadStringAsync(res, "vCenter SOAP call", ct).ConfigureAwait(false));
        return (doc, newCookie);
    }

    private static string Esc(string s) => SecurityElement.Escape(s) ?? "";
}
