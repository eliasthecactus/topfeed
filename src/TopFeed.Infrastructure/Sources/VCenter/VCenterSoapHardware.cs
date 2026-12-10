using System.Net;
using System.Security;
using System.Text;
using System.Xml.Linq;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Sources.VCenter;

public sealed record HostHardware(string? Vendor, string? Model, string? Serial, string? Uuid);

/// <summary>
/// Minimal vim25 SOAP client: Login, RetrievePropertiesEx of <c>HostSystem.hardware.systemInfo</c>, Logout.
/// REST does not expose ESXi serial/vendor/model. Only used when <c>hostHardwareViaSoap=true</c>.
/// </summary>
internal static class VCenterSoapHardware
{
    private const string SoapAction = "urn:vim25/7.0.3.0";
    private static readonly XNamespace Vim = "urn:vim25";

    public static async Task<IReadOnlyDictionary<string, HostHardware>> FetchAsync(
        HttpClient http, Uri baseUri, string user, string password, IReadOnlyCollection<string> hostMoRefs, CancellationToken ct)
    {
        var result = new Dictionary<string, HostHardware>(StringComparer.Ordinal);
        if (hostMoRefs.Count == 0) return result;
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
            var objects = string.Concat(hostMoRefs.Select(h => $"<objectSet><obj type=\"HostSystem\">{Esc(h)}</obj></objectSet>"));
            var (doc, _) = await CallAsync(http, endpoint, cookie,
                $"<RetrievePropertiesEx xmlns=\"urn:vim25\"><_this type=\"PropertyCollector\">{Esc(propertyCollector)}</_this><specSet><propSet><type>HostSystem</type><pathSet>hardware.systemInfo</pathSet></propSet>{objects}</specSet><options/></RetrievePropertiesEx>", ct).ConfigureAwait(false);
            while (true)
            {
                Parse(doc, result);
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
        return result;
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
        using var res = await http.SendAsync(req, ct).ConfigureAwait(false);
        // Faults are HTTP 500; the fault string can contain the user name, so it is not surfaced.
        if (res.StatusCode != HttpStatusCode.OK) throw new SourceApiException($"vCenter SOAP call failed with HTTP {(int)res.StatusCode}.", res.StatusCode);
        string? newCookie = null;
        if (res.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            newCookie = cookies.Select(c => c.Split(';')[0]).FirstOrDefault(c => c.StartsWith("vmware_soap_session", StringComparison.Ordinal));
        }
        await using var s = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var doc = await XDocument.LoadAsync(s, LoadOptions.None, ct).ConfigureAwait(false);
        return (doc, newCookie);
    }

    private static string Esc(string s) => SecurityElement.Escape(s) ?? "";
}
