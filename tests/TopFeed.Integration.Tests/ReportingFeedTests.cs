using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.OData;
using Microsoft.OData.Edm;
using Microsoft.OData.Edm.Csdl;
using TopFeed.Core.Alerts;
using TopFeed.Host.Explore;
using TopFeed.Host.Reporting;
using TopFeed.Host.Security;
using TopFeed.Infrastructure.Explore;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Reporting;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Integration.Tests;

/// <summary>The feed for Excel and Power BI on a real web server, asked over HTTP as those programs do.</summary>
public sealed class ReportingFeedTests
{
    private sealed class Feed : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public HttpClient Http { get; } = new();
        public string Root { get; }
        public string Key { get; private set; } = "";
        public ApiKeyService Keys => _app.Services.GetRequiredService<ApiKeyService>();
        public ReportingService Reporting => _app.Services.GetRequiredService<ReportingService>();
        public ExploreService Explore => _app.Services.GetRequiredService<ExploreService>();

        private Feed(WebApplication app)
        {
            _app = app;
            Root = app.Urls.First() + "/odata/v1/";
        }

        public static async Task<Feed> StartAsync(Pipeline p, int pageSize = 5000, string environment = "Development")
        {
            var b = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = environment });
            b.Logging.SetMinimumLevel(LogLevel.Warning);
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Reporting:PageSize"] = pageSize.ToString() });
            b.Services.AddSingleton(p.DbFactory);
            b.Services.AddSingleton(p.Services.GetRequiredService<SettingsStore>());
            b.Services.AddSingleton(p.Services.GetRequiredService<IntegrationStore>());
            b.Services.AddSingleton(p.Services.GetRequiredService<ITopdeskClientFactory>());
            b.Services.AddSingleton<ApiKeyService>();
            b.Services.AddSingleton<ExploreService>();
            b.Services.AddSingleton<ReportingService>();
            b.Services.AddRateLimiter(o => o.AddFixedWindowLimiter(ReportingEndpoints.RateLimit, l => { l.PermitLimit = 10_000; l.Window = TimeSpan.FromMinutes(1); }));
            var app = b.Build();
            app.UseRateLimiter();
            app.MapReportingFeed();
            await app.StartAsync();
            var feed = new Feed(app);
            feed.Key = await feed.Keys.CreateAsync("Report", ApiKeyService.Reporting);
            feed.Http.DefaultRequestHeaders.Authorization = Basic("topfeed", feed.Key);
            return feed;
        }

        public static AuthenticationHeaderValue Basic(string user, string password) => new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));

        public async Task<HttpStatusCode> StatusAsync(string address) => (await Http.GetAsync(Root + address)).StatusCode;

        public async Task<JsonElement> JsonAsync(string address)
        {
            var response = await Http.GetAsync(address.StartsWith("http", StringComparison.Ordinal) ? address : Root + address);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"{address}: {(int)response.StatusCode} {text}");
            return JsonDocument.Parse(text).RootElement;
        }

        /// <summary>All rows of a table, following the links to the next pages.</summary>
        public async Task<List<JsonElement>> RowsAsync(string address, Func<int, Task>? afterPage = null)
        {
            var rows = new List<JsonElement>();
            for (string? next = address; next is not null;)
            {
                var page = await JsonAsync(next);
                rows.AddRange(page.GetProperty("value").EnumerateArray());
                next = page.TryGetProperty("@odata.nextLink", out var link) ? link.GetString() : null;
                if (next is not null && afterPage is not null) await afterPage(rows.Count);
            }
            return rows;
        }

        public async Task<string> EverythingAsync()
        {
            var sb = new StringBuilder(await Http.GetStringAsync(Root + "$metadata"));
            foreach (var t in (await JsonAsync("")).GetProperty("value").EnumerateArray())
                foreach (var row in await RowsAsync(t.GetProperty("url").GetString()!)) sb.AppendLine(row.GetRawText());
            return sb.ToString();
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await _app.DisposeAsync();
        }
    }

    private static string? Text(JsonElement row, string column) => row.GetProperty(column).GetString();
    private static List<string?> Column(IEnumerable<JsonElement> rows, string column) => rows.Select(r => Text(r, column)).ToList();

    [Fact]
    public async Task Only_a_reporting_key_that_is_not_revoked_opens_the_feed()
    {
        await using var p = await Pipeline.CreateAsync();
        await using var feed = await Feed.StartAsync(p);
        Assert.Equal(HttpStatusCode.OK, await feed.StatusAsync("Devices"));

        async Task<HttpResponseMessage> With(Action<HttpRequestHeaders> set, string address = "Devices")
        {
            using var http = new HttpClient();
            set(http.DefaultRequestHeaders);
            return await http.GetAsync(feed.Root + address);
        }

        foreach (var address in new[] { "", "$metadata", "Devices", "Devices/$count", "Nothing" })
        {
            var none = await With(_ => { }, address);
            Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
            Assert.Equal("Basic", none.Headers.WwwAuthenticate.Single().Scheme);
        }
        Assert.Equal(HttpStatusCode.OK, (await With(h => h.Add("X-API-Key", feed.Key))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await With(h => h.Authorization = Feed.Basic(feed.Key, ""))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await With(h => h.Authorization = Feed.Basic("topfeed", feed.Key + "x"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await With(h => h.TryAddWithoutValidation("Authorization", "Basic not-base64!"))).StatusCode);
        foreach (var scope in new[] { "ingest", "monitoring" })
        {
            var other = await feed.Keys.CreateAsync("Other", scope);
            Assert.Equal(HttpStatusCode.Unauthorized, (await With(h => h.Authorization = Feed.Basic("topfeed", other))).StatusCode);
        }
        // And the other way round: a key for reports is good for nothing else.
        Assert.False(await feed.Keys.ValidateAsync(feed.Key, "ingest"));
        Assert.False(await feed.Keys.ValidateAsync(feed.Key, "monitoring"));

        await feed.Keys.RevokeAsync(await p.QueryAsync(db => db.ApiKeys.Where(k => k.Scope == ApiKeyService.Reporting).Select(k => k.Id).SingleAsync()));
        Assert.Equal(HttpStatusCode.Unauthorized, await feed.StatusAsync("Devices"));
    }

    [Fact]
    public async Task Without_https_the_feed_gives_nothing_even_with_a_key()
    {
        await using var p = await Pipeline.CreateAsync();
        await using var feed = await Feed.StartAsync(p, environment: Environments.Production);
        foreach (var address in new[] { "", "$metadata", "Devices" }) Assert.Equal(HttpStatusCode.Forbidden, await feed.StatusAsync(address));
    }

    [Fact]
    public async Task The_feed_only_reads()
    {
        await using var p = await Pipeline.CreateAsync();
        await using var feed = await Feed.StartAsync(p);
        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete })
            Assert.Equal(HttpStatusCode.MethodNotAllowed, (await feed.Http.SendAsync(new HttpRequestMessage(method, feed.Root + "Devices"))).StatusCode);
    }

    /// <summary>The reader of the OData library knows nothing of TopFeed: what it accepts follows the standard.</summary>
    [Fact]
    public async Task An_independent_reader_accepts_the_metadata_and_every_row()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var feed = await Feed.StartAsync(p, pageSize: 100);
        await feed.Explore.SaveViewAsync("Old 7-Zip", ExploreQuery.Default with { View = ExploreView.Installations }, "test");
        await feed.Explore.SaveViewAsync("By template", ExploreQuery.Default with { GroupBy = [ExploreFields.Template], Display = "groups" }, "test");

        IEdmModel model;
        using (var xml = XmlReader.Create(new StringReader(await feed.Http.GetStringAsync(feed.Root + "$metadata"))))
            Assert.True(CsdlReader.TryParse(xml, out model, out var errors), string.Join("; ", errors.Select(e => e.ErrorMessage)));
        var listed = (await feed.JsonAsync("")).GetProperty("value").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Equal(["Devices", "Installations", "Software", "Sources", "Alerts", "Changes", "Trends", "SoftwareTrends", "View_By_template", "View_Old_7_Zip", "Info"], listed);
        Assert.Equal(listed, model.EntityContainer.EntitySets().Select(s => s.Name));

        foreach (var set in model.EntityContainer.EntitySets())
        {
            var rows = 0;
            Uri? next = new(feed.Root + set.Name);
            while (next is not null)
            {
                using var response = await feed.Http.GetAsync(next);
                using var reader = new ODataMessageReader(new Message(response, await response.Content.ReadAsStreamAsync()),
                    new ODataMessageReaderSettings { Validations = ValidationKinds.All, BaseUri = new Uri(feed.Root) }, model);
                var resources = await reader.CreateODataResourceSetReaderAsync(set, set.EntityType);
                next = null;
                while (await resources.ReadAsync())
                {
                    if (resources.State == ODataReaderState.ResourceEnd) rows++;
                    if (resources.State == ODataReaderState.ResourceSetEnd) next = ((ODataResourceSet)resources.Item).NextPageLink;
                }
            }
            Assert.Equal(rows.ToString(), await feed.Http.GetStringAsync(feed.Root + set.Name + "/$count"));
            if (set.Name != "Changes") Assert.True(rows > 0, set.Name + " is empty");
        }
    }

    private sealed class Message(HttpResponseMessage response, Stream body) : IODataResponseMessage
    {
        public IEnumerable<KeyValuePair<string, string>> Headers => response.Headers.Concat(response.Content.Headers).Select(h => KeyValuePair.Create(h.Key, string.Join(',', h.Value)));
        public int StatusCode { get => (int)response.StatusCode; set => throw new NotSupportedException(); }
        public string? GetHeader(string name) => Headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
        public void SetHeader(string name, string value) => throw new NotSupportedException();
        public Stream GetStream() => body;
        public Task<Stream> GetStreamAsync(CancellationToken ct = default) => Task.FromResult(body);
    }

    [Fact]
    public async Task Values_have_their_type_and_agree_with_the_database()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var feed = await Feed.StartAsync(p);
        var devices = await feed.RowsAsync("Devices");
        Assert.Equal(await p.QueryAsync(db => db.Devices.CountAsync(d => d.TopdeskReadAt != null)), devices.Count);
        Assert.Contains(devices, d => d.GetProperty("ram_mb").ValueKind == JsonValueKind.Number);
        Assert.All(devices, d => Assert.True(d.GetProperty("Archived").ValueKind is JsonValueKind.True or JsonValueKind.False));
        var one = devices.First(d => d.GetProperty("LastSeen").ValueKind == JsonValueKind.String);
        var id = Guid.Parse(Text(one, "DeviceId")!);
        var seen = await p.QueryAsync(db => db.Devices.Where(d => d.Id == id).Select(d => d.LastSeenAt).SingleAsync());
        Assert.True((one.GetProperty("LastSeen").GetDateTimeOffset() - seen!.Value).Duration() < TimeSpan.FromSeconds(1));

        // The IDs connect the tables.
        var ids = Column(devices, "DeviceId").ToHashSet();
        var software = await feed.RowsAsync("Software");
        var installs = await feed.RowsAsync("Installations");
        Assert.NotEmpty(installs);
        Assert.All(installs, i => Assert.Contains(Text(i, "DeviceId"), ids));
        Assert.Equal(Column(software, "SoftwareId").Order(StringComparer.Ordinal), Column(installs, "SoftwareId").Distinct().Order(StringComparer.Ordinal));
        Assert.All(await feed.RowsAsync("Sources"), s => Assert.Contains(Text(s, "DeviceId"), ids));
        foreach (var s in software)
            Assert.Equal(installs.Count(i => Text(i, "SoftwareId") == Text(s, "SoftwareId") && !i.GetProperty("Archived").GetBoolean()), s.GetProperty("Devices").GetInt32());
    }

    [Fact]
    public async Task Filters_and_sorting_give_what_the_same_question_in_code_gives()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var feed = await Feed.StartAsync(p, pageSize: 20);
        var all = await feed.RowsAsync("Devices");
        double? Ram(JsonElement d) => d.GetProperty("ram_mb") is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : null;
        DateTimeOffset? Seen(JsonElement d) => d.GetProperty("LastSeen") is { ValueKind: JsonValueKind.String } t ? t.GetDateTimeOffset() : null;
        var limit = DateTimeOffset.UtcNow.AddDays(-30);

        (string Filter, Func<JsonElement, bool> Same)[] questions =
        [
            ("ram_mb ge 16384", d => Ram(d) >= 16384),
            ("ram_mb eq null", d => Ram(d) is null),
            ("not (ram_mb ge 16384)", d => Ram(d) < 16384),
            ("startswith(AssetId,'NB') and Archived eq false", d => Text(d, "AssetId")!.StartsWith("NB") && !d.GetProperty("Archived").GetBoolean()),
            ("contains(tolower(os),'windows') or Archived", d => Text(d, "os")?.Contains("windows", StringComparison.OrdinalIgnoreCase) == true || d.GetProperty("Archived").GetBoolean()),
            ($"LastSeen lt {limit:yyyy-MM-ddTHH:mm:ssZ}", d => Seen(d) < limit),
            ("Activity in ('Inactive','No source')", d => Text(d, "Activity") is "Inactive" or "No source"),
            ("Status ne 'in use'", d => Text(d, "Status") != "in use"),
        ];
        foreach (var (filter, same) in questions)
        {
            var expected = Column(all.Where(same), "DeviceId");
            Assert.True(expected.Count > 0 && expected.Count < all.Count, $"\"{filter}\" tests nothing");
            Assert.Equal(expected, Column(await feed.RowsAsync("Devices?$filter=" + Uri.EscapeDataString(filter)), "DeviceId"));
            Assert.Equal(expected.Count.ToString(), await feed.Http.GetStringAsync(feed.Root + "Devices/$count?$filter=" + Uri.EscapeDataString(filter)));
        }

        var sorted = await feed.RowsAsync("Devices?$orderby=ram_mb desc,AssetId&$select=AssetId,ram_mb");
        Assert.Equal(all.OrderByDescending(d => Ram(d) ?? double.MinValue).ThenBy(d => Text(d, "AssetId"), StringComparer.Ordinal).Select(d => Text(d, "AssetId")), Column(sorted, "AssetId"));
        Assert.All(sorted, r => Assert.Equal(["AssetId", "ram_mb"], r.EnumerateObject().Select(x => x.Name)));

        Assert.Equal(Column(all.Skip(7).Take(50), "DeviceId"), Column(await feed.RowsAsync("Devices?$skip=7&$top=50"), "DeviceId"));
        Assert.Equal(Column(sorted.Skip(5).Take(45), "AssetId"), Column(await feed.RowsAsync("Devices?$orderby=ram_mb desc,AssetId&$skip=5&$top=45"), "AssetId"));
        Assert.Empty(await feed.RowsAsync("Devices?$top=0"));
        var counted = await feed.JsonAsync("Devices?$top=3&$count=true");
        Assert.Equal((all.Count, 3), (counted.GetProperty("@odata.count").GetInt32(), counted.GetProperty("value").GetArrayLength()));
    }

    [Theory]
    [InlineData("Devices?$filter=nothing eq 1", 400)]
    [InlineData("Devices?$filter=AssetId eq", 400)]
    [InlineData("Devices?$top=-1", 400)]
    [InlineData("Devices?$skiptoken=abc", 400)]
    [InlineData("Devices?$apply=aggregate($count as n)", 501)]
    [InlineData("Devices?$expand=Installations", 501)]
    [InlineData("Devices?$search=x", 501)]
    [InlineData("Devices('x')", 501)]
    [InlineData("Devices/$count/x", 501)]
    [InlineData("Nothing", 404)]
    [InlineData("Devices?$format=xml", 415)]
    public async Task What_the_feed_cannot_do_is_an_error_and_never_a_wrong_answer(string address, int status)
    {
        await using var p = await Pipeline.CreateAsync();
        await using var feed = await Feed.StartAsync(p);
        Assert.Equal(status, (int)await feed.StatusAsync(address));
    }

    [Fact]
    public async Task A_sync_in_the_middle_of_a_download_neither_skips_nor_repeats_rows()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var feed = await Feed.StartAsync(p, pageSize: 25);
        foreach (var (table, key) in new[] { ("Devices", "DeviceId"), ("Sources", "SourceId") })
        {
            var before = Column(await feed.RowsAsync(table), key);
            Assert.Equal(before.Count, before.Distinct().Count());
            Assert.True(before.Count > 60);
            string? gone = null;
            var during = Column(await feed.RowsAsync(table, async read =>
            {
                if (gone is not null) return;
                // A row that was already sent disappears, so every later one moves up by one place.
                gone = before[3];
                var id = Guid.Parse(gone!);
                await p.QueryAsync(db => table == "Devices"
                    ? db.Devices.Where(d => d.Id == id).ExecuteUpdateAsync(s => s.SetProperty(d => d.TopdeskReadAt, (DateTimeOffset?)null))
                    : db.SourceRecords.Where(r => r.Id == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.IsDeleted, true)));
                await feed.Explore.GetAsync(reload: true);
            }), key);
            Assert.NotNull(gone);
            var stillThere = Column(await feed.RowsAsync(table), key);
            Assert.DoesNotContain(gone, stillThere);
            Assert.Equal(before, during);
        }
    }

    [Fact]
    public async Task A_field_that_is_switched_off_is_in_no_table()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var feed = await Feed.StartAsync(p);
        var os = ExploreFields.TopdeskPrefix + "os";
        await feed.Explore.SaveViewAsync("With system", ExploreQuery.Default with { Columns = [os] }, "test");
        await feed.Explore.SaveViewAsync("Grouped by system", ExploreQuery.Default with { GroupBy = [os], Display = "groups" }, "test");
        await feed.Explore.SaveViewAsync("Only Windows", ExploreQuery.Default with { Filters = [new ExploreFilter(os, ExploreOp.Contains, ["Windows"])] }, "test");
        await feed.Explore.SaveViewAsync("Search", ExploreQuery.Default with { Columns = [os], Search = "Windows" }, "test");
        // A change of the field, as a sync notices it.
        await p.QueryAsync(async db =>
        {
            db.FieldHistory.Add(new DeviceFieldHistoryEntity { DeviceId = await db.Devices.Where(d => d.TopdeskReadAt != null).Select(d => d.Id).FirstAsync(), FieldKey = "os_name", OldValue = "Windows 10", NewValue = "Windows 11", Source = "Intune", At = DateTimeOffset.UtcNow });
            return await db.SaveChangesAsync();
        });
        var before = await feed.EverythingAsync();
        Assert.Contains("View_Only_Windows", before);
        Assert.Contains("\"os\":\"Microsoft Windows 11", before);
        Assert.Contains("\"NewValue\":\"Windows 11\"", before);
        Assert.Contains("\"Measure\":\"Operating system\"", before);

        await feed.Reporting.ChangeAsync(c => c with { Fields = c.Fields.Select(f => f.Id == "os" ? f with { Off = true } : f).ToList() }, "test");
        var after = await feed.EverythingAsync();
        Assert.DoesNotContain("Name=\"os\"", after);
        Assert.DoesNotContain("Windows 11", after);
        Assert.DoesNotContain("Windows 10", after);
        Assert.DoesNotContain("\"Measure\":\"Operating system", after);
        // Views that need the field to say which rows they have are gone, the others only lose the column.
        Assert.DoesNotContain("View_Only_Windows", after);
        Assert.DoesNotContain("View_Grouped_by_system", after);
        Assert.Contains("View_With_system", after);
        Assert.Empty(await feed.RowsAsync("View_Search"));

        await feed.Reporting.ChangeAsync(c => c with { Fields = c.Fields.Select(f => f.Id == "os" ? f with { Off = false } : f).ToList() }, "test");
        Assert.Contains("\"os\":\"Microsoft Windows 11", await feed.EverythingAsync());
    }

    [Fact]
    public async Task What_the_sources_report_goes_with_the_field_it_is_written_to()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var feed = await Feed.StartAsync(p, pageSize: 50);
        var before = await feed.RowsAsync("Sources");
        Assert.Contains(before, r => Text(r, "HostName") is not null);
        Assert.Contains(before, r => Text(r, "SerialNumber") is not null);
        await feed.Reporting.ChangeAsync(c => c with { Fields = c.Fields.Select(f => f with { Off = f.Id is "hostname" or "serial" }).ToList() }, "test");
        var after = await feed.RowsAsync("Sources");
        Assert.Equal(before.Select(r => (Text(r, "SourceId"), Text(r, "Integration"))), after.Select(r => (Text(r, "SourceId"), Text(r, "Integration"))));
        Assert.All(after, r => Assert.False(r.TryGetProperty("HostName", out _) || r.TryGetProperty("SerialNumber", out _)));
    }

    /// <summary>These alerts name a record by its host name, or by its serial number when it has none. The ones about push agents only know the host name.</summary>
    [Theory]
    [InlineData("hostname")]
    [InlineData("serial")]
    public async Task Titles_of_alerts_name_no_value_of_a_field_that_is_switched_off(string field)
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        AlertType[] agents = [AlertType.AgentErrors, AlertType.AgentApprovalPending];
        AlertType[] naming = [AlertType.UnknownDevice, AlertType.MatchConflict, AlertType.HostnameUncorroborated, AlertType.DuplicateSerial, AlertType.ValueNotWritten, .. agents];
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            foreach (var type in naming.Append(AlertType.SyncFailure))
                db.Alerts.Add(new AlertEntity { Id = Guid.CreateVersion7(), Type = type.ToString(), DedupKey = $"test:{type}", Title = $"About SECRET-7 ({type})", FirstRaisedAt = DateTimeOffset.UtcNow, LastRaisedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        await using var feed = await Feed.StartAsync(p);
        Assert.Equal(naming.Length + 1, Column(await feed.RowsAsync("Alerts"), "Title").Count(t => t!.Contains("SECRET-7", StringComparison.Ordinal)));
        await feed.Reporting.ChangeAsync(c => c with { Fields = c.Fields.Select(f => f with { Off = f.Id == field }).ToList() }, "test");
        Assert.Equal((field == "hostname" ? [] : agents).Append(AlertType.SyncFailure).Select(t => $"About SECRET-7 ({t})").Order(),
            Column(await feed.RowsAsync("Alerts"), "Title").Where(t => t!.Contains("SECRET-7", StringComparison.Ordinal)).Order());
    }

    /// <summary>The page counts in the database what the feed reads: both must mean the same rows.</summary>
    [Fact]
    public async Task The_numbers_of_rows_on_the_page_are_those_of_the_feed()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var feed = await Feed.StartAsync(p);
        foreach (var t in (await feed.Reporting.GetAsync()).Tables)
            Assert.Equal((await feed.RowsAsync(t.Name)).Count, await t.CountAsync(default));
    }

    [Fact]
    public async Task Accounts_and_access_are_only_in_the_feed_once_switched_on()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var feed = await Feed.StartAsync(p);
        await feed.Explore.SaveViewAsync("Accounts", ExploreQuery.Default with { Columns = [ExploreFields.AccessPrefix + ExploreFields.AccessAccountNames] }, "test");
        Assert.DoesNotContain("access_", await feed.EverythingAsync());
        await feed.Reporting.ChangeAsync(c => c with { IncludeAccess = true }, "test");
        Assert.Contains("access_account_names", await feed.Http.GetStringAsync(feed.Root + "$metadata"));
        Assert.Contains("access_account_names", (await feed.RowsAsync("View_Accounts"))[0].GetRawText());
    }

    /// <summary>Otherwise a value would be readable although the TOPdesk field with it is switched off.</summary>
    [Fact]
    public async Task A_view_that_filters_by_a_security_value_is_not_in_the_feed_and_the_page_can_say_why()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var feed = await Feed.StartAsync(p);
        var encrypted = ExploreQuery.Default with { Filters = [new ExploreFilter(ExploreFields.Encryption, ExploreOp.Is, ["On"])] };
        await feed.Explore.SaveViewAsync("Encrypted", encrypted, "test");
        await feed.Explore.SaveViewAsync("Column only", ExploreQuery.Default with { Columns = [ExploreFields.AssetId, ExploreFields.Tpm] }, "test");
        Assert.Equal(HttpStatusCode.NotFound, await feed.StatusAsync("View_Encrypted"));
        Assert.DoesNotContain("TPM", (await feed.RowsAsync("View_Column_only"))[0].GetRawText(), StringComparison.OrdinalIgnoreCase);
        var now = await feed.Reporting.GetAsync();
        Assert.Equal(["Drive encryption"], ReportingTables.MissingFields(now.Data, now.Config, encrypted));
    }

    [Fact]
    public async Task Columns_stay_the_same_while_topdesk_does_not_answer_and_when_a_field_is_empty_everywhere()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        string columns;
        await using (var feed = await Feed.StartAsync(p)) columns = await feed.Http.GetStringAsync(feed.Root + "$metadata");
        Assert.Contains("<Property Name=\"ram_mb\" Type=\"Edm.Double\"", columns);

        await p.QueryAsync(db => db.Database.ExecuteSqlRawAsync("update devices set topdesk_fields_json = topdesk_fields_json - 'ram_mb'"));
        p.TopdeskOverride = System.Reflection.DispatchProxy.Create<ITopdeskClient, UnreachableTopdesk>();
        // A new start of TopFeed: nothing is known from before but what is stored.
        await using var again = await Feed.StartAsync(p);
        Assert.Equal(columns, await again.Http.GetStringAsync(again.Root + "$metadata"));
        Assert.All(await again.RowsAsync("Devices"), d => Assert.Equal(JsonValueKind.Null, d.GetProperty("ram_mb").ValueKind));
    }

    [Fact]
    public async Task A_saved_view_is_a_table_with_the_rows_of_the_page()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await using var feed = await Feed.StartAsync(p);
        var installs = new ExploreQuery { View = ExploreView.Installations, Filters = [new ExploreFilter(ExploreFields.Product, ExploreOp.Contains, ["Chrome"])] };
        var groups = ExploreQuery.Default with { GroupBy = [ExploreFields.Template], Display = "groups" };
        await feed.Explore.SaveViewAsync("Geräte mit Chrome!", installs, "test");
        await feed.Explore.SaveViewAsync("Vorlagen", groups, "test");
        var data = await feed.Explore.GetAsync();

        var rows = await feed.RowsAsync("View_Geraete_mit_Chrome");
        var expected = ExploreEngine.Run(data, installs, DateTimeOffset.UtcNow);
        Assert.True(rows.Count > 0);
        Assert.Equal(expected.Rows.Count, rows.Count);
        Assert.All(rows, r => Assert.Contains("Chrome", Text(r, "Product")));

        var templates = await feed.RowsAsync("View_Vorlagen");
        Assert.Equal(ExploreEngine.Run(data, groups, DateTimeOffset.UtcNow).Groups.Select(g => (g.Keys[0], g.Devices)),
            templates.Select(r => (Text(r, "Template")!, r.GetProperty("Devices").GetInt32())));

        await feed.Explore.DeleteViewAsync("Vorlagen", "test");
        Assert.Equal(HttpStatusCode.NotFound, await feed.StatusAsync("View_Vorlagen"));
    }

    [Fact]
    public async Task Trends_have_one_set_per_day_and_software_one_per_week()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.RunAsync();
        await p.RunAsync();
        await using var feed = await Feed.StartAsync(p, pageSize: 7);
        var today = TrendRecorder.DayOf(DateTimeOffset.UtcNow);
        var trends = await feed.RowsAsync("Trends");
        Assert.All(trends, t => Assert.Equal(today.ToString("yyyy-MM-dd"), Text(t, "Day")));
        Assert.Equal(trends.Count, trends.Select(t => (Text(t, "Measure"), Text(t, "Value"))).Distinct().Count());
        var active = await p.QueryAsync(db => db.Devices.CountAsync(d => d.TopdeskReadAt != null && !d.TopdeskArchived));
        foreach (var measure in new[] { TrendRecorder.OperatingSystem, TrendRecorder.OperatingSystemVersion, TrendRecorder.Template, TrendRecorder.Status, TrendRecorder.Activity,
                     TrendRecorder.Encryption, TrendRecorder.Tpm, TrendRecorder.SecureBoot, TrendRecorder.BiosPassword, TrendRecorder.Compliance })
            Assert.Equal(active, trends.Where(t => Text(t, "Measure") == measure).Sum(t => t.GetProperty("Count").GetInt32()));
        Assert.Contains(trends, t => (Text(t, "Measure"), Text(t, "Value")) == (TrendRecorder.Source, "CrowdStrike Falcon"));
        Assert.Contains(trends, t => (Text(t, "Measure"), Text(t, "Value")) == (TrendRecorder.Encryption, "On"));
        // The words of the pages, and a version that is already in the name of the system is not there twice.
        Assert.Subset(new HashSet<string?> { "Active", "Inactive", "No source" }, trends.Where(t => Text(t, "Measure") == TrendRecorder.Activity).Select(t => Text(t, "Value")).ToHashSet());
        var versions = Column(trends.Where(t => Text(t, "Measure") == TrendRecorder.OperatingSystemVersion), "Value");
        Assert.Contains("Ubuntu 24.04", versions);
        Assert.Contains("Windows 11 24H2", versions);
        Assert.DoesNotContain("Ubuntu 24.04 24.04", versions);
        Assert.Equal(await p.QueryAsync(db => db.Alerts.CountAsync(a => a.Status == "open")), trends.Where(t => Text(t, "Measure") == TrendRecorder.OpenAlerts).Sum(t => t.GetProperty("Count").GetInt32()));

        // The dashboards also get the numbers per template, whose sum is that of the feed; the feed does not have them twice.
        var perTemplate = await p.QueryAsync(db => db.TrendCounts.Where(t => t.Template != "").GroupBy(t => new { t.Measure, t.Value }).Select(g => new { g.Key.Measure, g.Key.Value, Count = g.Sum(t => t.Count) }).ToListAsync());
        var together = await p.QueryAsync(db => db.TrendCounts.Where(t => t.Template == "" && t.Measure != TrendRecorder.OpenAlerts).ToListAsync());
        Assert.Equal(together.Select(t => (t.Measure, t.Value, t.Count)).Order(), perTemplate.Select(t => (t.Measure, t.Value, t.Count)).Order());

        // Another day, months later, adds its own set; days in between without a sync are simply missing.
        var later = DateTimeOffset.UtcNow.AddDays(200);
        await using (var db = await p.DbFactory.CreateDbContextAsync()) await TrendRecorder.RecordAsync(db, await p.Services.GetRequiredService<SettingsStore>().MappingAsync(), later, default);
        var both = await feed.RowsAsync("Trends");
        Assert.Equal(trends.Count * 2, both.Count);
        Assert.Equal(trends.Select(t => t.GetRawText()), both.Take(trends.Count).Select(t => t.GetRawText()));

        var weeks = await feed.RowsAsync("SoftwareTrends");
        var software = await feed.RowsAsync("Software");
        Assert.Equal([TrendRecorder.WeekOf(today).ToString("yyyy-MM-dd"), TrendRecorder.WeekOf(TrendRecorder.DayOf(later)).ToString("yyyy-MM-dd")], Column(weeks, "Week").Distinct());
        Assert.Equal(software.Where(s => s.GetProperty("Devices").GetInt32() > 0).Select(s => (Text(s, "SoftwareId"), s.GetProperty("Devices").GetInt32())),
            weeks.Take(weeks.Count / 2).Select(w => (Text(w, "SoftwareId"), w.GetProperty("Devices").GetInt32())));
    }

    [Theory]
    [InlineData(2026, 12, 27, 21)] // Sunday
    [InlineData(2026, 12, 28, 28)] // Monday
    [InlineData(2026, 12, 30, 28)]
    public void A_week_starts_on_monday(int year, int month, int day, int monday) =>
        Assert.Equal(new DateOnly(year, month, monday), TrendRecorder.WeekOf(new DateOnly(year, month, day)));

    [Fact]
    public async Task A_sync_is_fine_when_the_trends_cannot_be_stored()
    {
        await using var p = await Pipeline.CreateAsync();
        await p.QueryAsync(db => db.Database.ExecuteSqlRawAsync("drop table trend_counts"));
        Assert.Equal("ok", (await p.Orchestrator.RunAsync("manual")).Status);
        // Nothing half done: the software of the week is stored together with the counts or not at all.
        Assert.Equal(0, await p.QueryAsync(db => db.SoftwareTrends.CountAsync()));
    }

    /// <summary>Every call fails, as when TOPdesk is down.</summary>
    private class UnreachableTopdesk : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) => throw new HttpRequestException("TOPdesk does not answer");
    }
}
