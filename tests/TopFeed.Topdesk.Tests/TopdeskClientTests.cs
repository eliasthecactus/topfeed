using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Topdesk;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Topdesk.Tests;

public class TopdeskClientTests
{
    private const string TemplatesJson = """
        {"dataSet":[{"id":"tpl-1","text":"Computer"}]}
        """;
    private const string TemplateDetailJson = """
        {"id":"tpl-1","fields":[
          {"id":"serial","text":"Serial number","type":"text"},
          {"id":"form_factor","text":"Form factor","type":"dropdown","options":[{"id":"opt-nb","text":"Notebook"},{"id":"opt-pc","text":"Desktop"}]},
          {"id":"installed","text":"Installed","type":"datagrid"}
        ]}
        """;

    [Fact]
    public async Task Templates_are_read_with_fields_options_and_basic_auth()
    {
        var (client, handler, _) = TestConfig.Client(r => r.Uri.AbsolutePath switch
        {
            "/tas/api/assetmgmt/templates" => StubHandler.Json(TemplatesJson),
            "/tas/api/assetmgmt/templates/tpl-1" => StubHandler.Json(TemplateDetailJson),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var templates = await client.GetTemplatesAsync(CancellationToken.None);

        var tpl = Assert.Single(templates);
        Assert.Equal(("tpl-1", "Computer"), (tpl.Id, tpl.Name));
        Assert.Equal(["serial", "form_factor", "installed"], tpl.Fields.Select(f => f.Id));
        Assert.Equal([("opt-nb", "Notebook"), ("opt-pc", "Desktop")], tpl.Fields[1].Options);

        var expectedAuth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("api_topfeed:" + TestConfig.Password));
        Assert.All(handler.Requests, r => Assert.Equal(expectedAuth, r.Authorization));
        Assert.All(handler.Requests, r => Assert.Equal("topdesk.example.ch", r.Uri.Host));
    }

    [Fact]
    public void Template_fields_keyed_object_shape_is_parsed()
    {
        var node = JsonNode.Parse("""{"fields":{"serial":{"displayName":"Serial","fieldType":"text"}}}""");
        var field = Assert.Single(TopdeskClient.ParseTemplateFields(node));
        Assert.Equal(("serial", "Serial", "text"), (field.Id, field.Name, field.Type));
    }

    [Fact]
    public async Task Asset_list_pages_until_empty_page_reads_archived_and_dedupes()
    {
        var (client, handler, _) = TestConfig.Client(r =>
        {
            var q = r.Uri.Query;
            if (r.Uri.AbsolutePath == "/tas/api/assetmgmt/templates") return StubHandler.Json(TemplatesJson);
            if (r.Uri.AbsolutePath == "/tas/api/assetmgmt/templates/tpl-1") return StubHandler.Json(TemplateDetailJson);
            if (q.Contains("archived=false") && q.Contains("pageStart=0"))
                return StubHandler.Json("""{"dataSet":[{"id":"a1","name":"NB-1","archived":false,"serial":"S1","form_factor":{"id":"opt-nb","name":"Notebook"},"@status":"OPERATIONAL"},{"id":"a2","name":"NB-2","serial":null}]}""");
            if (q.Contains("archived=false") && q.Contains("pageStart=2"))
                return StubHandler.Json("""{"dataSet":[{"id":"a2","name":"NB-2"}]}"""); // duplicate from offset paging
            if (q.Contains("archived=true") && q.Contains("pageStart=0"))
                return StubHandler.Json("""{"dataSet":[{"id":"a9","name":"OLD-1","archived":true}]}""");
            return StubHandler.Json("""{"dataSet":[]}""");
        }, new() { ["pageSize"] = "2" });

        var assets = new List<TopdeskAsset>();
        await foreach (var a in client.GetAssetsAsync(["tpl-1"], null, CancellationToken.None)) assets.Add(a);

        Assert.Equal(["a1", "a2", "a9"], assets.Select(a => a.Id));
        var a1 = assets[0];
        Assert.Equal("NB-1", a1.Name);
        Assert.Equal("tpl-1", a1.TemplateId);
        Assert.Equal("Computer", a1.TemplateName);
        Assert.Equal("S1", a1.Fields["serial"]);
        Assert.Equal("opt-nb", a1.Fields["form_factor"]);
        Assert.Equal("OPERATIONAL", a1.Status);
        Assert.False(a1.Archived);
        Assert.Null(assets[1].Fields["serial"]);
        Assert.True(assets[2].Archived);
        // A field that was asked for and is not in the answer is an empty one. A data grid is not asked for.
        Assert.Null(assets[2].Fields["serial"]);
        Assert.Equal(["form_factor", "serial"], assets[2].Fields.Keys.Order());

        var listCalls = handler.Requests.Where(r => r.Uri.AbsolutePath == "/tas/api/assetmgmt/assets").ToList();
        // Two pages and the empty one that ends the list, then one archived page and its empty one.
        Assert.Equal(5, listCalls.Count);
        var first = Uri.UnescapeDataString(listCalls[0].Uri.Query);
        Assert.Contains("templateId=tpl-1", first);
        Assert.Contains("pageSize=2", first);
        Assert.Contains("fields=name,archived,serial,form_factor", first);
        Assert.DoesNotContain("installed", first); // grid fields are not requested in lists
    }

    [Fact]
    public void Delta_query_uses_modification_date_filter()
    {
        var q = Uri.UnescapeDataString(TopdeskClient.BuildAssetListQuery("t", false, null, new DateTimeOffset(2026, 12, 9, 13, 30, 0, TimeSpan.FromHours(1)), 0, 50));
        Assert.Contains("$filter=modificationDate gt '2026-12-09T12:30:00Z'", q);
        Assert.DoesNotContain("fields=", q);
    }

    [Fact]
    public async Task Single_asset_with_data_and_metadata_shape_and_404()
    {
        var (client, _, _) = TestConfig.Client(r => r.Uri.AbsolutePath switch
        {
            "/tas/api/assetmgmt/assets/a1" => StubHandler.Json("""
                {"data":{"name":"SRV-01","serial":"CZ1","ram_mb":16384,"ignore_dynamic_sync":false},
                 "metadata":{"templateId":"tpl-2","templateName":"Server","archived":true,"modificationDate":"2026-12-01T08:00:00Z"}}
                """),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var a = await client.GetAssetAsync("a1", CancellationToken.None);
        Assert.NotNull(a);
        Assert.Equal(("a1", "SRV-01", "tpl-2", "Server", true), (a.Id, a.Name, a.TemplateId, a.TemplateName, a.Archived));
        Assert.Equal("16384", a.Fields["ram_mb"]);
        Assert.Equal("false", a.Fields["ignore_dynamic_sync"]);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero), a.ModifiedAt);
        Assert.False(a.Fields.ContainsKey("name"));

        Assert.Null(await client.GetAssetAsync("missing", CancellationToken.None));
    }

    [Fact]
    public async Task A_dropdown_value_keeps_its_option_id_and_name()
    {
        var (client, _, _) = TestConfig.Client(r => r.Uri.AbsolutePath switch
        {
            "/tas/api/assetmgmt/assets/a1" => StubHandler.Json("""
                {"data":{"name":"NB-01","hersteller-notebook":{"id":"opt-hp","name":"HP"},"serial":"CZ1"},"metadata":{"templateId":"tpl-1"}}
                """),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var a = await client.GetAssetAsync("a1", CancellationToken.None);
        Assert.Equal("opt-hp", a!.Fields["hersteller-notebook"]);
        Assert.Equal(("opt-hp", "HP"), a.Options["hersteller-notebook"]);
        Assert.False(a.Options.ContainsKey("serial"));
    }

    [Fact]
    public void The_fields_TOPdesk_refused_are_read_from_the_error()
    {
        // As TOPdesk answered a create with a manufacturer that is not an option of the dropdown field.
        var ex = new TopdeskApiException(HttpStatusCode.BadRequest, "POST", "/tas/api/assetmgmt/assets",
            """{"errors":[{"fieldName":"hersteller-notebook","fieldTitle":"{assetmgmt.overview.column.hersteller-notebook}","message":"Drop-down-Wert ist ungültig."},{"fieldName":"typ","message":"x"}]}""");
        Assert.Equal([("hersteller-notebook", (string?)"Drop-down-Wert ist ungültig."), ("typ", "x")], ex.FieldErrors());
        Assert.Empty(new TopdeskApiException(HttpStatusCode.InternalServerError, "POST", "/x", ex.ResponseExcerpt).FieldErrors());
    }

    [Fact]
    public async Task Update_posts_partial_body_with_field_ids()
    {
        var (client, handler, _) = TestConfig.Client(_ => StubHandler.Json("{}"));
        await client.UpdateAssetAsync("a 1", new Dictionary<string, string?>
        {
            ["serial"] = "5CG123", ["ignore_dynamic_sync"] = "true", ["model"] = null,
        }, CancellationToken.None);

        // The word "true" makes the client look up the field types first (GET templates).
        var req = Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.Equal("/tas/api/assetmgmt/assets/a%201", req.Uri.AbsolutePath);
        var body = JsonNode.Parse(req.Body!)!.AsObject();
        Assert.Equal("5CG123", (string?)body["serial"]);
        Assert.True((bool)body["ignore_dynamic_sync"]!);
        Assert.True(body.ContainsKey("model"));
        Assert.Null(body["model"]);
    }

    [Fact]
    public async Task Empty_update_sends_nothing()
    {
        var (client, handler, _) = TestConfig.Client(_ => StubHandler.Json("{}"));
        await client.UpdateAssetAsync("a1", new Dictionary<string, string?>(), CancellationToken.None);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Create_sends_template_and_returns_id()
    {
        var (client, handler, _) = TestConfig.Client(_ => StubHandler.Json("""{"id":"new-1"}""", HttpStatusCode.Created));
        var id = await client.CreateAssetAsync("tpl-sw", "Google Chrome 131", new Dictionary<string, string?> { ["product"] = "Google Chrome" }, CancellationToken.None);
        Assert.Equal("new-1", id);
        var body = JsonNode.Parse(Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post).Body!)!;
        Assert.Equal("tpl-sw", (string?)body["type_id"]);
        Assert.Equal("Google Chrome 131", (string?)body["name"]);
        Assert.Equal("Google Chrome", (string?)body["product"]);
    }

    [Fact]
    public async Task A_template_that_numbers_its_assets_gets_no_name_from_TopFeed()
    {
        var (client, handler, _) = TestConfig.Client(r => r.Method == HttpMethod.Get && r.Uri.AbsolutePath.EndsWith("/assets/blank", StringComparison.Ordinal)
            ? StubHandler.Json("""{"data":{},"metadata":{"autoNumbering":{"enabled":true,"prefix":"SW-","minLength":5}}}""")
            : StubHandler.Json("""{"id":"new-2"}""", HttpStatusCode.Created));
        await client.CreateAssetAsync("tpl-sw", "Microsoft Visual Studio Tools for Applications 2019 16.0.31110", new Dictionary<string, string?> { ["product"] = "VSTA" }, CancellationToken.None);
        await client.CreateAssetAsync("tpl-sw", "Google Chrome 131", new Dictionary<string, string?>(), CancellationToken.None);

        var posts = handler.Requests.Where(r => r.Method == HttpMethod.Post).Select(r => JsonNode.Parse(r.Body!)!.AsObject()).ToList();
        Assert.Equal(2, posts.Count);
        Assert.All(posts, b => Assert.False(b.ContainsKey("name")));
        Assert.Equal("VSTA", (string?)posts[0]["product"]);
        // Asked once per template.
        Assert.Single(handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/assets/blank", StringComparison.Ordinal));
        Assert.Contains("templateId=tpl-sw", handler.Requests.First(r => r.Method == HttpMethod.Get).Uri.Query);
    }

    [Fact]
    public async Task When_TOPdesk_wants_an_Asset_ID_after_all_the_name_is_sent()
    {
        var (client, handler, _) = TestConfig.Client(r => r.Method == HttpMethod.Get
            ? StubHandler.Json("""{"data":{},"metadata":{"autoNumbering":{"enabled":true}}}""")
            : r.Body!.Contains("\"name\"", StringComparison.Ordinal)
                ? StubHandler.Json("""{"id":"new-3"}""", HttpStatusCode.Created)
                : StubHandler.Json("""{"errors":[{"fieldName":"name","fieldTitle":"Asset-ID","message":"Feld kann nicht leer sein"}]}""", HttpStatusCode.BadRequest));
        Assert.Equal("new-3", await client.CreateAssetAsync("tpl-sw", "7-Zip 24.08", new Dictionary<string, string?>(), CancellationToken.None));
        Assert.Equal("new-3", await client.CreateAssetAsync("tpl-sw", "7-Zip 24.09", new Dictionary<string, string?>(), CancellationToken.None));

        var posts = handler.Requests.Where(r => r.Method == HttpMethod.Post).Select(r => JsonNode.Parse(r.Body!)!.AsObject()).ToList();
        Assert.Equal(3, posts.Count);   // without the name, again with it; the next one with it at once
        Assert.False(posts[0].ContainsKey("name"));
        Assert.Equal("7-Zip 24.08", (string?)posts[1]["name"]);
        Assert.Equal("7-Zip 24.09", (string?)posts[2]["name"]);
    }

    [Fact]
    public async Task The_length_of_a_text_field_is_read_once()
    {
        var (client, handler, _) = TestConfig.Client(r => r.Uri.AbsolutePath.EndsWith("/fields/name", StringComparison.Ordinal)
            ? StubHandler.Json("""{"id":"name","fieldType":"textField","properties":{"maxLength":50,"multilineSupport":false}}""")
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        Assert.Equal(50, await client.GetTextFieldMaxLengthAsync("name", CancellationToken.None));
        Assert.Equal(50, await client.GetTextFieldMaxLengthAsync("name", CancellationToken.None));
        Assert.Null(await client.GetTextFieldMaxLengthAsync("nothing", CancellationToken.None));
        Assert.Single(handler.Requests, r => r.Uri.AbsolutePath.EndsWith("/fields/name", StringComparison.Ordinal));
        Assert.Contains("application/x.topdesk-am-fields-v2+json", handler.Requests.First().Accept);
    }

    // As TOPdesk answers (shortened from a real tenant): the grid lives in "@gridwidgetfield_{widget}", its rows are
    // assets of the template in properties.templateId, and the column "name" has the ID "name-1".
    private const string GridKey = "@gridwidgetfield_a000eb23-f8ec-4f44-8c6a-ca13a2a2761d";
    private const string HostJson = """
        {"metadata":{"tabs":[{"columns":[{"widgets":[{"widgetType":"gridWidget","title":"Sources","fieldId":"@gridwidgetfield_a000eb23-f8ec-4f44-8c6a-ca13a2a2761d"}]}]}]},
         "data":{"unid":"host-1","@etag":"2026-12-12T21:50:19.053","@gridwidgetfield_a000eb23-f8ec-4f44-8c6a-ca13a2a2761d":["row-keep","row-old"]},
         "fields":{"@gridwidgetfield_a000eb23-f8ec-4f44-8c6a-ca13a2a2761d":{"fieldName":"@gridwidgetfield_a000eb23-f8ec-4f44-8c6a-ca13a2a2761d","displayName":"Sources",
           "properties":{"templateId":"1c0cdaef-403a-4417-9998-e96d8215b59e"},"fieldType":"assetIdListField","valueType":"ID_LIST"}}}
        """;
    private const string RowsJson = """
        {"columns":[{"fieldName":"source","displayName":"source","properties":{"maxLength":80}},
                    {"fieldName":"name-1","displayName":"name","properties":{"maxLength":5}}],
         "dataSet":[{"unid":"row-keep","source":"Intune","name-1":"NB-1","archived":false},
                    {"unid":"row-old","@etag":"row-old-etag","source":"vCenter","name-1":"NB-1","archived":false}]}
        """;

    private static HttpResponseMessage GridTenant(RecordedRequest r) => (r.Method.Method, r.Uri.AbsolutePath) switch
    {
        ("GET", "/tas/api/assetmgmt/assets/host-1") => StubHandler.Json(HostJson),
        ("GET", "/tas/api/assetmgmt/assets/getGridFieldValues") => StubHandler.Json(RowsJson),
        ("POST", "/tas/api/assetmgmt/assets/gridFieldAsset") => StubHandler.Json("{}"),
        ("POST", "/tas/api/assetmgmt/assets/deleteGridFieldAsset") => StubHandler.Json("""{"deleted":["row-old"],"etag":"etag-after-delete"}"""),
        ("POST", "/tas/api/assetmgmt/assets") => StubHandler.Json("""{"data":{"unid":"row-new"}}"""),
        ("POST", "/tas/api/assetmgmt/assets/host-1") => StubHandler.Json("{}"),
        _ => new HttpResponseMessage(HttpStatusCode.NotFound),
    };

    [Theory]
    [InlineData("@gridwidgetfield_a000eb23-f8ec-4f44-8c6a-ca13a2a2761d")]
    [InlineData("a000eb23-f8ec-4f44-8c6a-ca13a2a2761d")]
    [InlineData("Sources")]
    public async Task Grid_rows_are_kept_deleted_and_created_as_TOPdesk_stores_them(string configured)
    {
        var (client, handler, _) = TestConfig.Client(GridTenant);
        await client.SetGridAsync("host-1", configured,
        [
            new Dictionary<string, string?> { ["source"] = "Intune", ["name"] = "NB-1" },
            new Dictionary<string, string?> { ["source"] = "Push agent", ["name"] = "NB-1-long", ["unknown_column"] = "x" },
        ], null, CancellationToken.None);

        var requests = handler.Requests.ToList();
        Assert.Equal(GridKey, System.Web.HttpUtility.ParseQueryString(requests[1].Uri.Query)["fieldId"]);

        var delete = requests.Single(r => r.Uri.AbsolutePath.EndsWith("deleteGridFieldAsset"));
        Assert.Contains("assetId=row-old", delete.Uri.Query);
        Assert.Contains("hostAssetId=host-1", delete.Uri.Query);
        var deleteBody = JsonNode.Parse(delete.Body!)!;
        Assert.Equal("2026-12-12T21:50:19.053", (string?)deleteBody["@etag"]);
        Assert.Equal("""["row-keep"]""", (string?)deleteBody[GridKey]);

        var create = JsonNode.Parse(requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/tas/api/assetmgmt/assets").Body!)!;
        Assert.Equal("1c0cdaef-403a-4417-9998-e96d8215b59e", (string?)create["type_id"]);
        Assert.Equal("Push agent", (string?)create["source"]);
        Assert.Equal("NB-1-", (string?)create["name-1"]); // the column takes 5 characters
        Assert.Null(create["name"]);
        Assert.Null(create["unknown_column"]);

        var host = JsonNode.Parse(requests.Last().Body!)!;
        Assert.Equal("/tas/api/assetmgmt/assets/host-1", requests.Last().Uri.AbsolutePath);
        Assert.Equal("host-1", (string?)host["unid"]);
        Assert.Equal("etag-after-delete", (string?)host["@etag"]);
        Assert.Equal("""["row-keep","row-new"]""", (string?)host[GridKey]);
    }

    [Theory]
    [InlineData("DNS server", "dns_servers", true)]
    [InlineData("DNS-Servers", "dns_servers", true)]
    [InlineData("Gateways", "gateway", true)]
    [InlineData("IP addresses", "ip_addresses", true)]
    [InlineData("dhcp", "dhcp", true)]
    [InlineData("DNS", "dns_servers", false)]
    [InlineData("Type", "mac", false)]
    [InlineData(null, "mac", false)]
    public void Grid_columns_are_recognised_by_name_whatever_the_spelling(string? column, string key, bool same) =>
        Assert.Equal(same, TopdeskClient.SameColumn(column, key));

    [Fact]
    public async Task Columns_named_in_their_own_way_get_the_values()
    {
        const string rows = """
            {"columns":[{"fieldName":"source","displayName":"Quelle"},{"fieldName":"dns-1","displayName":"DNS server"},
                        {"fieldName":"gw-2","displayName":"Gateways"}],"dataSet":[]}
            """;
        var (client, handler, _) = TestConfig.Client(r => r.Uri.AbsolutePath.EndsWith("getGridFieldValues", StringComparison.Ordinal) ? StubHandler.Json(rows) : GridTenant(r));
        await client.SetGridAsync("host-1", GridKey,
            [new Dictionary<string, string?> { ["source"] = "Push agent", ["dns_servers"] = "10.0.0.1, 10.0.0.2", ["gateway"] = "10.0.0.254" }], ["source"], CancellationToken.None);

        var create = JsonNode.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/tas/api/assetmgmt/assets").Body!)!;
        Assert.Equal("10.0.0.1, 10.0.0.2", (string?)create["dns-1"]);
        Assert.Equal("10.0.0.254", (string?)create["gw-2"]);
        Assert.Equal("Push agent", (string?)create["source"]);
    }

    [Fact]
    public async Task Comparing_a_grid_reads_its_rows_once_and_tells_what_is_different()
    {
        const string rows = """
            {"columns":[{"fieldName":"product","displayName":"Product","properties":{"maxLength":10}},{"fieldName":"v-1","displayName":"Version"}],
             "dataSet":[{"unid":"r1","product":"7-Zip","v-1":"24.08 "},{"unid":"r2","product":"Firefox","v-1":"1"},{"unid":"r3","product":"By hand","v-1":"9"},
                        {"unid":"r4","product":"Old","v-1":"1","archived":true},{"unid":"r5","product":"A very lon","v-1":null}]}
            """;
        var (client, handler, _) = TestConfig.Client(_ => StubHandler.Json(rows));
        static IReadOnlyDictionary<string, string?> Row(string product, string version) =>
            new Dictionary<string, string?> { ["product"] = product, ["version"] = version, ["status"] = "Installed" };

        // The status has no column, the long name is cut to what the column takes, an empty value is the same as none.
        var difference = await client.CompareGridAsync("host-1", GridKey, [Row("7-Zip", "24.08"), Row("Firefox", "2"), Row("Gone", "1"), Row("A very long name", "")], ["product"], CancellationToken.None);
        Assert.Equal(new GridDifference(Missing: 1, Changed: 1, Extra: 1), difference);
        Assert.Equal("the list was changed in TOPdesk: 1 missing, 1 changed, 1 too many", difference.ToString());
        Assert.EndsWith("getGridFieldValues", Assert.Single(handler.Requests, r => r.Uri.AbsolutePath.Contains("assetmgmt")).Uri.AbsolutePath);

        Assert.False((await client.CompareGridAsync("host-1", GridKey, [Row("A very long name", ""), Row("By hand", "9"), Row("Firefox", "1"), Row("7-Zip", "24.08")], ["product"], CancellationToken.None)).Any);
    }

    [Fact]
    public async Task Asset_IDs_are_searched_over_all_templates_and_archived_ones()
    {
        var (client, handler, _) = TestConfig.Client(r =>
        {
            var q = r.Uri.Query;
            var first = q.Contains("pageStart=0");
            if (q.Contains("archived=false")) return StubHandler.Json(first ? """{"dataSet":[{"id":"1","name":"PC-00041"},{"id":"2","name":"PC-00007"}]}""" : """{"dataSet":[]}""");
            return StubHandler.Json(first ? """{"dataSet":[{"id":"3","name":"PC-00050"}]}""" : """{"dataSet":[]}""");
        });
        var names = await client.GetAssetNamesAsync("PC-", CancellationToken.None);
        Assert.Equal(["PC-00007", "PC-00041", "PC-00050"], names.Order());
        Assert.All(handler.Requests, r =>
        {
            Assert.Contains("nameFragment=PC-", r.Uri.Query);
            Assert.Contains("fields=name", r.Uri.Query);
            Assert.DoesNotContain("templateId", r.Uri.Query);
        });
    }

    [Fact]
    public async Task The_columns_of_a_grid_are_read_from_the_asset()
    {
        var (client, _, _) = TestConfig.Client(GridTenant);
        var columns = await client.GetGridColumnsAsync("host-1", "Sources", CancellationToken.None);
        Assert.Equal([("source", "source"), ("name-1", "name")], columns!);
        Assert.Null(await client.GetGridColumnsAsync("host-1", "No such grid", CancellationToken.None));
    }

    [Fact]
    public async Task A_grid_that_is_already_right_is_only_read()
    {
        var (client, handler, _) = TestConfig.Client(GridTenant);
        await client.SetGridAsync("host-1", GridKey,
        [
            new Dictionary<string, string?> { ["source"] = "Intune", ["name"] = "NB-1" },
            new Dictionary<string, string?> { ["source"] = "vCenter", ["name"] = "NB-1" },
        ], ["source"], CancellationToken.None);
        Assert.All(handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task A_row_with_the_same_key_is_updated_in_place()
    {
        var (client, handler, _) = TestConfig.Client(GridTenant);
        var change = await client.SetGridAsync("host-1", GridKey,
        [
            new Dictionary<string, string?> { ["source"] = "Intune", ["name"] = "NB-1" },
            new Dictionary<string, string?> { ["source"] = "vCenter", ["name"] = "NB-2" },
        ], ["source"], CancellationToken.None);

        var post = Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.Equal("/tas/api/assetmgmt/assets/gridFieldAsset", post.Uri.AbsolutePath);
        Assert.Contains("assetId=row-old", post.Uri.Query);
        Assert.Contains("hostAssetId=host-1", post.Uri.Query);
        var body = JsonNode.Parse(post.Body!)!.AsObject();
        Assert.Equal("NB-2", (string?)body["name-1"]);
        Assert.Equal("row-old-etag", (string?)body["@etag"]);
        Assert.False(body.ContainsKey("source")); // only what changed
        Assert.Equal(("""{"vCenter":"name: NB-1"}""", """{"vCenter":"name: NB-2"}"""), change.Text(["source"]));
    }

    [Fact]
    public async Task A_list_that_becomes_empty_says_what_was_in_it()
    {
        var (client, _, _) = TestConfig.Client(GridTenant);
        var change = await client.SetGridAsync("host-1", GridKey, [], ["source"], CancellationToken.None);
        Assert.Equal(("""{"Intune":"name: NB-1","vCenter":"name: NB-1"}""", """{"Intune":null,"vCenter":null}"""), change.Text(["source"]));
    }

    [Fact]
    public async Task Two_rows_with_the_same_key_become_one()
    {
        // As the network list had one row per source before: the first row is updated, the other one deleted.
        var (client, handler, _) = TestConfig.Client(GridTenant);
        await client.SetGridAsync("host-1", GridKey, [new Dictionary<string, string?> { ["source"] = "Intune, vCenter", ["name"] = "NB-1" }], ["name"], CancellationToken.None);

        var posts = handler.Requests.Where(r => r.Method == HttpMethod.Post).ToList();
        Assert.Equal(1, posts.Count(r => r.Uri.AbsolutePath.EndsWith("/gridFieldAsset", StringComparison.Ordinal)));
        Assert.Equal("Intune, vCenter", (string?)JsonNode.Parse(posts[0].Body!)!["source"]);
        Assert.Equal(1, posts.Count(r => r.Uri.AbsolutePath.EndsWith("/deleteGridFieldAsset", StringComparison.Ordinal)));
        Assert.DoesNotContain(posts, r => r.Uri.AbsolutePath.EndsWith("/assets", StringComparison.Ordinal)); // none created
    }

    // A row TOPdesk shows in the grid although the asset does not list it: what an interrupted write can leave behind.
    private static readonly string StuckRows = RowsJson.Replace("\"dataSet\":[", "\"dataSet\":[{\"unid\":\"row-stuck\",\"source\":\"Intune\",\"name-1\":\"NB-1\",\"archived\":false},");
    private static readonly Dictionary<string, string?>[] RightRows =
        [new() { ["source"] = "Intune", ["name"] = "NB-1" }, new() { ["source"] = "vCenter", ["name"] = "NB-1" }];

    [Fact]
    public async Task A_row_the_grid_shows_but_the_asset_does_not_list_is_deleted()
    {
        var (client, handler, _) = TestConfig.Client(r => r.Uri.AbsolutePath.EndsWith("getGridFieldValues", StringComparison.Ordinal) ? StubHandler.Json(StuckRows) : GridTenant(r));
        Assert.Equal(new GridDifference(0, 0, 1), await client.CompareGridAsync("host-1", GridKey, RightRows, ["source"], CancellationToken.None));
        var change = await client.SetGridAsync("host-1", GridKey, RightRows, ["source"], CancellationToken.None);

        // Only that one, although it has the values of a row that is wanted: the row the asset lists stays.
        var post = Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.EndsWith("/deleteGridFieldAsset", post.Uri.AbsolutePath);
        Assert.Contains("assetId=row-stuck", post.Uri.Query);
        Assert.Equal("""["row-keep","row-old"]""", (string?)JsonNode.Parse(post.Body!)![GridKey]);
        Assert.Equal(("""{"Intune":"name: NB-1"}""", """{"Intune":null}"""), change.Text(["source"]));
    }

    [Fact]
    public async Task A_stuck_row_TOPdesk_does_not_delete_holds_back_no_other_row_and_is_not_called_deleted()
    {
        var (client, handler, log) = TestConfig.Client(r => r.Uri.AbsolutePath.EndsWith("getGridFieldValues", StringComparison.Ordinal) ? StubHandler.Json(StuckRows)
            : r.Uri.Query.Contains("assetId=row-stuck") ? new HttpResponseMessage(HttpStatusCode.BadRequest) : GridTenant(r));
        var change = await client.SetGridAsync("host-1", GridKey, [RightRows[0], new Dictionary<string, string?> { ["source"] = "Push agent", ["name"] = "NB-1" }], ["source"], CancellationToken.None);

        Assert.Equal("""["row-keep","row-new"]""", (string?)JsonNode.Parse(handler.Requests.Last().Body!)![GridKey]);
        Assert.Contains(log.Messages, m => m.Contains("row-stuck"));
        Assert.Equal(("""{"Push agent":null,"vCenter":"name: NB-1"}""", """{"Push agent":"name: NB-1","vCenter":null}"""), change.Text(["source"]));
    }

    [Fact]
    public async Task Without_the_right_to_delete_a_stuck_row_the_write_fails()
    {
        var (client, _, _) = TestConfig.Client(r => r.Uri.AbsolutePath.EndsWith("getGridFieldValues", StringComparison.Ordinal) ? StubHandler.Json(StuckRows)
            : r.Uri.Query.Contains("assetId=row-stuck") ? new HttpResponseMessage(HttpStatusCode.Forbidden) : GridTenant(r));
        await Assert.ThrowsAsync<TopdeskApiException>(() => client.SetGridAsync("host-1", GridKey, RightRows, ["source"], CancellationToken.None));
    }

    [Fact]
    public async Task A_row_TOPdesk_does_not_let_update_is_replaced()
    {
        var (client, handler, _) = TestConfig.Client(r => r.Uri.AbsolutePath.EndsWith("/gridFieldAsset", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.BadRequest) : GridTenant(r));
        await client.SetGridAsync("host-1", GridKey,
        [
            new Dictionary<string, string?> { ["source"] = "Intune", ["name"] = "NB-1" },
            new Dictionary<string, string?> { ["source"] = "vCenter", ["name"] = "NB-2" },
        ], ["source"], CancellationToken.None);

        var requests = handler.Requests.ToList();
        Assert.Contains("assetId=row-old", requests.Single(r => r.Uri.AbsolutePath.EndsWith("deleteGridFieldAsset", StringComparison.Ordinal)).Uri.Query);
        var create = JsonNode.Parse(requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/tas/api/assetmgmt/assets").Body!)!;
        Assert.Equal("NB-2", (string?)create["name-1"]);
        Assert.Equal("""["row-keep","row-new"]""", (string?)JsonNode.Parse(requests.Last().Body!)![GridKey]);
    }

    [Fact]
    public async Task After_an_update_the_host_etag_is_read_again_before_the_host_is_written()
    {
        var hostReads = 0;
        var (client, handler, _) = TestConfig.Client(r =>
        {
            if (r.Method == HttpMethod.Get && r.Uri.AbsolutePath == "/tas/api/assetmgmt/assets/host-1" && ++hostReads == 2)
                return StubHandler.Json(HostJson.Replace("2026-12-12T21:50:19.053", "etag-after-update"));
            return GridTenant(r);
        });
        await client.SetGridAsync("host-1", GridKey,
        [
            new Dictionary<string, string?> { ["source"] = "Intune", ["name"] = "NB-1" },
            new Dictionary<string, string?> { ["source"] = "vCenter", ["name"] = "NB-2" },
            new Dictionary<string, string?> { ["source"] = "Push agent", ["name"] = "NB-1" },
        ], ["source"], CancellationToken.None);

        Assert.Equal(2, hostReads);
        Assert.DoesNotContain(handler.Requests, r => r.Uri.AbsolutePath.EndsWith("deleteGridFieldAsset", StringComparison.Ordinal));
        var host = JsonNode.Parse(handler.Requests.Last().Body!)!;
        Assert.Equal("etag-after-update", (string?)host["@etag"]);
        Assert.Equal("""["row-keep","row-old","row-new"]""", (string?)host[GridKey]);
    }

    [Fact]
    public async Task Dropdown_options_are_read_with_their_names()
    {
        var (client, handler, _) = TestConfig.Client(r => r.Uri.AbsolutePath.EndsWith("/dropdowns/hersteller-notebook", StringComparison.Ordinal)
            ? StubHandler.Json("""{"results":[{"id":"o-1","name":"Lenovo"},{"id":"o-2","name":"VMware, Inc."}]}""")
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var options = await client.GetDropdownOptionsAsync("hersteller-notebook", CancellationToken.None);
        Assert.Equal([("o-1", "Lenovo"), ("o-2", "VMware, Inc.")], options!);
        Assert.Contains("field=name", Assert.Single(handler.Requests).Uri.Query);
        // A field that is no dropdown.
        Assert.Null(await client.GetDropdownOptionsAsync("hostname", CancellationToken.None));
    }

    [Fact]
    public async Task A_grid_the_asset_does_not_have_is_refused_with_a_hint()
    {
        var (client, _, _) = TestConfig.Client(GridTenant);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.SetGridAsync("host-1", "Network", [], null, CancellationToken.None));
        Assert.Contains("Reload fields from TOPdesk", ex.Message);
    }

    [Fact]
    public async Task Incident_payload_is_encoded_and_truncated()
    {
        var (client, handler, _) = TestConfig.Client(_ => StubHandler.Json("""{"id":"x","number":"I2612 001"}"""));
        var number = await client.CreateIncidentAsync(new TopdeskIncidentRequest(
            new string('A', 100), "Host <script>alert(1)</script>\nline2", null, "TopFeed", "6f1a3c1e-0000-4000-8000-000000000001"), CancellationToken.None);

        Assert.Equal("I2612 001", number);
        var req = Assert.Single(handler.Requests);
        Assert.Equal("/tas/api/incidents", req.Uri.AbsolutePath);
        var body = JsonNode.Parse(req.Body!)!;
        Assert.Equal(80, ((string)body["briefDescription"]!).Length);
        Assert.Equal("Host &lt;script&gt;alert(1)&lt;/script&gt;<br>line2", (string?)body["request"]);
        Assert.Equal("TopFeed", (string?)body["category"]!["name"]);
        Assert.Equal("6f1a3c1e-0000-4000-8000-000000000001", (string?)body["operatorGroup"]!["id"]);
        Assert.Equal("TopFeed", (string?)body["caller"]!["dynamicName"]);
    }

    [Fact]
    public async Task Errors_and_logs_never_contain_the_password()
    {
        var (client, _, logger) = TestConfig.Client(_ => StubHandler.Json("""{"message":"boom"}""", HttpStatusCode.InternalServerError));
        var ex = await Assert.ThrowsAsync<TopdeskApiException>(() => client.UpdateAssetAsync("a1", new Dictionary<string, string?> { ["x"] = "y" }, CancellationToken.None));
        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("api_topfeed:" + TestConfig.Password));
        Assert.DoesNotContain(TestConfig.Password, ex.ToString());
        Assert.DoesNotContain(b64, ex.ToString());
        Assert.NotEmpty(logger.Messages);
        Assert.All(logger.Messages, m => { Assert.DoesNotContain(TestConfig.Password, m); Assert.DoesNotContain(b64, m); });
    }

    [Fact]
    public async Task Test_reports_bad_credentials()
    {
        var (client, _, _) = TestConfig.Client(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var result = await client.TestAsync(CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Contains("401", result.Message);
        Assert.DoesNotContain(TestConfig.Password, result.Message);
    }

    [Fact]
    public async Task Client_retries_429_through_throttle()
    {
        var calls = 0;
        var (client, _, _) = TestConfig.Client(_ => ++calls == 1
            ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            : StubHandler.Json("""{"dataSet":[]}"""));
        var templates = await client.GetTemplatesAsync(CancellationToken.None);
        Assert.Empty(templates);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("http://topdesk.example.ch")]
    [InlineData("https://user:pw@topdesk.example.ch")]
    [InlineData("not a url")]
    public void Insecure_or_invalid_base_url_is_rejected(string url) =>
        Assert.Throws<InvalidOperationException>(() => TopdeskClient.NormalizeBaseUrl(url));

    [Fact]
    public void Base_url_is_normalized() =>
        Assert.Equal("https://x.topdesk.net/", TopdeskClient.NormalizeBaseUrl("https://x.topdesk.net/tas/api/").ToString());

    [Fact]
    public void Factory_returns_shared_fake_or_http_client()
    {
        var services = new ServiceCollection().AddLogging().AddTopFeedTopdesk().BuildServiceProvider();
        var factory = services.GetRequiredService<ITopdeskClientFactory>();
        Assert.Same(FakeTopdeskClient.Shared, factory.Create(TestConfig.Topdesk() with { UseFake = true }));
        Assert.IsType<TopdeskClient>(factory.Create(TestConfig.Topdesk()));
        Assert.Throws<InvalidOperationException>(() => factory.Create(TestConfig.Topdesk() with { Type = IntegrationType.Intune }));
    }
}
