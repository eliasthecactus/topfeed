using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Primitives;
using TopFeed.Host.Security;
using TopFeed.Infrastructure.Reporting;
using TopFeed.Infrastructure.Sync;

namespace TopFeed.Host.Reporting;

/// <summary>
/// The read-only OData v4 feed for Excel and Power BI under /odata/v1: the list of tables, $metadata, and one address per
/// table. Every request needs a key for reporting; there is nothing to write to.
/// </summary>
public static class ReportingEndpoints
{
    public const string Root = "/odata";
    public const string Path = Root + "/v1";
    public const string RateLimit = "reporting";
    /// <summary>Rows in one answer (<c>Reporting:PageSize</c>). The next ones follow under the link at its end.</summary>
    private const int DefaultPageSize = 5000;
    private const string Json = "application/json;odata.metadata=minimal;odata.streaming=true;charset=utf-8";

    /// <summary>Letters such as "ä" as they are: the answer is data for a program, never part of a page.</summary>
    private static readonly JsonWriterOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly JsonSerializerOptions PlainText = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Requests answered at the same time. Sorting a large table needs memory, so the others wait.</summary>
    private static readonly SemaphoreSlim Slots = new(8, 8);

    public static void MapReportingFeed(this WebApplication app)
    {
        app.MapMethods(Path + "/{**path}", [HttpMethods.Get], HandleAsync).RequireRateLimiting(RateLimit).AllowAnonymous().InArea(AccessArea.Reporting).ExcludeFromDescription();
    }

    private static async Task HandleAsync(HttpContext ctx, ApiKeyService keys, ReportingService reporting, IHostEnvironment environment, IConfiguration configuration, string? path)
    {
        var ct = ctx.RequestAborted;
        ctx.Response.Headers["OData-Version"] = "4.0";
        ctx.Response.Headers.CacheControl = "no-store";
        if (!ctx.Request.IsHttps && !environment.IsDevelopment())
        {
            await ErrorAsync(ctx, 403, "The feed is only available over HTTPS. Behind a reverse proxy, let TopFeed trust the proxy (Certificates page).");
            return;
        }
        if (await keys.FindAsync(PresentedKey(ctx.Request), ApiKeyService.Reporting, ct) is null)
        {
            ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"TopFeed\", charset=\"UTF-8\"";
            await ErrorAsync(ctx, 401, "A key for Excel and Power BI is needed. Sign in with \"Basic\": any user name, and the key as the password.");
            return;
        }
        await Slots.WaitAsync(ct);
        try { await AnswerAsync(ctx, await reporting.GetAsync(ct), (path ?? "").Trim('/'), Math.Clamp(configuration.GetValue("Reporting:PageSize", DefaultPageSize), 1, 100_000)); }
        catch (ODataRequestException ex) when (!ctx.Response.HasStarted) { await ErrorAsync(ctx, ex.Status, ex.Message); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* the client is gone */ }
        finally { Slots.Release(); }
    }

    /// <summary>
    /// The key from the password of a Basic sign-in (what Excel and Power BI offer) or from X-API-Key (scripts). Someone who
    /// typed it as the user name and left the password empty gets in as well.
    /// </summary>
    public static string? PresentedKey(HttpRequest request)
    {
        if (request.Headers["X-API-Key"].FirstOrDefault() is { Length: > 0 } header) return header.Trim();
        if (!AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var auth) || !"Basic".Equals(auth.Scheme, StringComparison.OrdinalIgnoreCase) || auth.Parameter is null) return null;
        try
        {
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(auth.Parameter)).Split(':', 2);
            return (parts.Length == 2 && parts[1].Trim().Length > 0 ? parts[1] : parts[0]).Trim();
        }
        catch (FormatException) { return null; }
    }

    private static async Task AnswerAsync(HttpContext ctx, ReportingService.Contents feed, string path, int pageSize)
    {
        var root = $"{ctx.Request.Scheme}://{ctx.Request.Host}{ctx.Request.PathBase}{Path}/";
        if (path.Length == 0) { await ServiceAsync(ctx, feed.Tables, root); return; }
        var model = ODataModel.Build(feed.Tables);
        if (path == "$metadata")
        {
            ctx.Response.ContentType = "application/xml;charset=utf-8";
            await ctx.Response.WriteAsync(ODataModel.Metadata(model), ctx.RequestAborted);
            return;
        }
        var parts = path.Split('/');
        var table = feed.Tables.FirstOrDefault(t => t.Name == parts[0]);
        if (table is null)
            throw parts[0].Contains('(') || parts[0].StartsWith('$')
                ? new ODataRequestException(501, "This feed gives whole tables only, no single rows, functions or batches.")
                : new ODataRequestException(404, $"There is no table \"{parts[0]}\" in this feed.");
        if (parts.Length > 2 || parts.Length == 2 && parts[1] != "$count") throw new ODataRequestException(501, "This feed gives whole tables only, no single rows or values.");
        var query = new ODataQuery(model, table, ctx.Request.Query);
        if (parts.Length == 2)
        {
            var count = await query.CountAsync(ctx.RequestAborted);
            ctx.Response.ContentType = "text/plain;charset=utf-8";
            await ctx.Response.WriteAsync(count.ToString(System.Globalization.CultureInfo.InvariantCulture), ctx.RequestAborted);
            return;
        }
        await TableAsync(ctx, table, query, root, pageSize);
    }

    private static async Task ServiceAsync(HttpContext ctx, IReadOnlyList<ReportTable> tables, string root)
    {
        ctx.Response.ContentType = Json;
        await using var json = new Utf8JsonWriter(ctx.Response.BodyWriter, Plain);
        json.WriteStartObject();
        json.WriteString("@odata.context", root + "$metadata");
        json.WriteStartArray("value");
        foreach (var t in tables)
        {
            json.WriteStartObject();
            json.WriteString("name", t.Name);
            if (t.Title != t.Name) json.WriteString("title", t.Title);
            json.WriteString("kind", "EntitySet");
            json.WriteString("url", t.Name);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteEndObject();
        await json.FlushAsync(ctx.RequestAborted);
    }

    private static async Task TableAsync(HttpContext ctx, ReportTable table, ODataQuery query, string root, int pageSize)
    {
        var ct = ctx.RequestAborted;
        var count = query.Count ? await query.CountAsync(ct) : (long?)null;
        ctx.Response.ContentType = Json;
        await using var json = new Utf8JsonWriter(ctx.Response.BodyWriter, Plain);
        json.WriteStartObject();
        json.WriteString("@odata.context", $"{root}$metadata#{table.Name}" + (query.AllColumns ? "" : $"({string.Join(',', query.Columns.Select(c => table.Columns[c].Name))})"));
        if (count is { } n) json.WriteNumber("@odata.count", n);
        json.WriteStartArray("value");
        var names = table.Columns.Select(c => JsonEncodedText.Encode(c.Name)).ToArray();
        var page = new ODataQuery.Page();
        long handed = 0;
        await foreach (var row in query.RowsAsync(pageSize, page, ct))
        {
            json.WriteStartObject();
            foreach (var c in query.Columns)
            {
                json.WritePropertyName(names[c]);
                ODataQuery.WriteValue(json, row[c]);
            }
            json.WriteEndObject();
            // Hand what is written to the client from time to time, so a long table does not pile up in memory.
            if (json.BytesCommitted + json.BytesPending - handed < 64 * 1024) continue;
            await json.FlushAsync(ct);
            await ctx.Response.BodyWriter.FlushAsync(ct);
            handed = json.BytesCommitted;
        }
        json.WriteEndArray();
        if (page.Next is { } next) json.WriteString("@odata.nextLink", NextLink(ctx.Request, root + table.Name, next));
        json.WriteEndObject();
        await json.FlushAsync(ct);
    }

    /// <summary>The same question for the next page. $top and $skip are in the token; the count was given on the first page.</summary>
    private static string NextLink(HttpRequest request, string address, string token)
    {
        var kept = request.Query.Where(q => q.Key is not ("$top" or "$skip" or "$count" or "$skiptoken"))
            .SelectMany(q => q.Value, (q, v) => new KeyValuePair<string, StringValues>(q.Key, v));
        return address + QueryString.Create(kept.Append(new("$skiptoken", token)));
    }

    private static Task ErrorAsync(HttpContext ctx, int status, string message)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json;charset=utf-8";
        return ctx.Response.WriteAsync(JsonSerializer.Serialize(new { error = new { code = status.ToString(System.Globalization.CultureInfo.InvariantCulture), message } }, PlainText), ctx.RequestAborted);
    }
}
