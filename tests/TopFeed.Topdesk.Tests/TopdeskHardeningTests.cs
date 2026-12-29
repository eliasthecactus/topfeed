using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Web;
using TopFeed.Core.Alerts;
using TopFeed.Infrastructure.Notifications;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Topdesk.Tests;

/// <summary>Asset paging, field handling, incident text budget, shared 429 backoff, strict mail addresses.</summary>
public class TopdeskHardeningTests
{
    private const string TemplatesJson = """{"dataSet":[{"id":"tpl-1","text":"Computer"}]}""";
    private const string TemplateDetailJson = """
        {"id":"tpl-1","fields":[
          {"id":"serial","text":"Serial number","type":"text"},
          {"id":"comment","text":"Comment","type":"text"},
          {"id":"in_use","text":"In use","type":"boolean"}
        ]}
        """;

    private static HttpResponseMessage? Templates(RecordedRequest r) => r.Uri.AbsolutePath switch
    {
        "/tas/api/assetmgmt/templates" => StubHandler.Json(TemplatesJson),
        "/tas/api/assetmgmt/templates/tpl-1" => StubHandler.Json(TemplateDetailJson),
        _ => null,
    };

    private static int PageStart(RecordedRequest r) => int.Parse(HttpUtility.ParseQueryString(r.Uri.Query)["pageStart"]!);

    private static async Task<List<TopdeskAsset>> ReadAll(TopdeskClient client)
    {
        var assets = new List<TopdeskAsset>();
        await foreach (var a in client.GetAssetsAsync(["tpl-1"], null, CancellationToken.None)) assets.Add(a);
        return assets;
    }

    // ------------------------------------------------------------------ paging

    [Fact]
    public async Task Asset_list_is_read_to_the_end_when_TOPdesk_caps_the_page_size()
    {
        // 100 are asked for, the server never returns more than 2 per page.
        var all = Enumerable.Range(1, 5).Select(i => $$"""{"id":"a{{i}}","name":"NB-{{i}}"}""").ToList();
        var (client, handler, _) = TestConfig.Client(r =>
        {
            if (Templates(r) is { } t) return t;
            if (r.Uri.Query.Contains("archived=true")) return StubHandler.Json("""{"dataSet":[]}""");
            return StubHandler.Json($$"""{"dataSet":[{{string.Join(',', all.Skip(PageStart(r)).Take(2))}}]}""");
        });

        var assets = await ReadAll(client);

        Assert.Equal(["a1", "a2", "a3", "a4", "a5"], assets.Select(a => a.Id));
        var starts = handler.Requests.Where(r => r.Uri.AbsolutePath.EndsWith("/assets") && r.Uri.Query.Contains("archived=false")).Select(PageStart);
        Assert.Equal([0, 2, 4, 5], starts); // advances by what was received, ends on the empty page
    }

    [Fact]
    public async Task Asset_list_fails_when_TOPdesk_ignores_pageStart()
    {
        var (client, _, _) = TestConfig.Client(r => Templates(r) ?? StubHandler.Json("""{"dataSet":[{"id":"a1","name":"NB-1"},{"id":"a2","name":"NB-2"}]}"""),
            new() { ["pageSize"] = "2" });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAll(client));

        Assert.Contains("same page of assets twice", ex.Message);
    }

    [Fact]
    public async Task Asset_list_that_never_ends_fails_at_the_page_cap()
    {
        var handler = new StubHandler(r => Templates(r) ?? StubHandler.Json($$"""{"dataSet":[{"id":"a{{PageStart(r)}}","name":"x"},{"id":"b{{PageStart(r)}}","name":"y"}]}"""));
        var client = new TopdeskClient(new HttpClient(handler), TestConfig.Topdesk(), new TopdeskRequestThrottle(100_000, 4)) { MaxAssetPages = 5 };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAll(client));

        Assert.Contains("did not end after 5 pages", ex.Message);
    }

    [Fact]
    public async Task A_field_TOPdesk_refuses_in_the_list_is_left_out_and_the_others_are_still_read()
    {
        var (client, _, logger) = TestConfig.Client(r =>
        {
            if (Templates(r) is { } t) return t;
            var fields = HttpUtility.ParseQueryString(r.Uri.Query)["fields"] ?? "";
            if (fields.Split(',').Contains("comment")) return StubHandler.Json("""{"errors":[{"message":"Unknown field"}]}""", HttpStatusCode.BadRequest);
            if (r.Uri.Query.Contains("archived=true") || PageStart(r) > 0) return StubHandler.Json("""{"dataSet":[]}""");
            return StubHandler.Json("""{"dataSet":[{"id":"a1","name":"NB-1","serial":"S1","in_use":true}]}""");
        });

        var asset = Assert.Single(await ReadAll(client));

        Assert.Equal("S1", asset.Fields["serial"]);
        Assert.Equal("true", asset.Fields["in_use"]);
        Assert.Contains(logger.Messages, m => m.Contains("refused the field(s) comment"));
        // Not read is not empty: an empty field that TopFeed wrote before is written again.
        Assert.False(asset.Fields.ContainsKey("comment"));
    }

    [Fact]
    public async Task A_400_that_no_single_field_explains_is_not_swallowed()
    {
        var (client, _, _) = TestConfig.Client(r => Templates(r) ?? StubHandler.Json("""{"message":"bad request"}""", HttpStatusCode.BadRequest));

        var ex = await Assert.ThrowsAsync<TopdeskApiException>(() => ReadAll(client));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
    }

    // ------------------------------------------------------------------ fields

    [Fact]
    public async Task Status_metadata_is_the_status_and_not_a_field()
    {
        var (client, _, _) = TestConfig.Client(r =>
        {
            if (Templates(r) is { } t) return t;
            if (r.Uri.Query.Contains("archived=true") || PageStart(r) > 0) return StubHandler.Json("""{"dataSet":[]}""");
            return StubHandler.Json("""{"dataSet":[{"id":"a1","name":"NB-1","serial":"S1","@status":"OPERATIONAL","@etag":"7"}]}""");
        });

        var asset = Assert.Single(await ReadAll(client));

        Assert.Equal("OPERATIONAL", asset.Status);
        // The other fields of the template were asked for and are empty.
        Assert.Equal(["comment", "in_use", "serial"], asset.Fields.Keys.Order());
        Assert.Equal("S1", Assert.Single(asset.Fields.Values, v => v is not null));
    }

    [Fact]
    public async Task A_configured_status_field_stays_a_field()
    {
        var (client, _, _) = TestConfig.Client(r =>
        {
            if (Templates(r) is { } t) return t;
            if (r.Uri.Query.Contains("archived=true") || PageStart(r) > 0) return StubHandler.Json("""{"dataSet":[]}""");
            return StubHandler.Json("""{"dataSet":[{"id":"a1","name":"NB-1","lifecycle":{"id":"opt-1","name":"In use"}}]}""");
        }, new() { ["statusFieldId"] = "lifecycle" });

        var asset = Assert.Single(await ReadAll(client));

        Assert.Equal("In use", asset.Status);           // the status lists hold the names people see
        Assert.Equal("opt-1", asset.StatusOptionId);
        Assert.Equal("opt-1", asset.Fields["lifecycle"]); // mappings keep the option ID
    }

    private const string LifecycleOptions = """{"results":[{"id":"opt-1","name":"In use"},{"id":"opt-2","name":"Inactive"},{"id":"opt-3","name":"Disposed"}]}""";

    [Fact]
    public async Task A_status_that_comes_as_a_bare_option_id_is_read_as_its_name()
    {
        var (client, _, _) = TestConfig.Client(r =>
        {
            if (Templates(r) is { } t) return t;
            if (r.Uri.AbsolutePath.EndsWith("/dropdowns/lifecycle")) return StubHandler.Json(LifecycleOptions);
            if (r.Uri.Query.Contains("archived=true") || PageStart(r) > 0) return StubHandler.Json("""{"dataSet":[]}""");
            return StubHandler.Json("""{"dataSet":[{"id":"a1","name":"NB-1","lifecycle":"opt-2"},{"id":"a2","name":"NB-2","lifecycle":"something else"}]}""");
        }, new() { ["statusFieldId"] = "lifecycle" });

        var assets = await ReadAll(client);

        Assert.Equal(("Inactive", "opt-2"), (assets[0].Status, assets[0].StatusOptionId));
        Assert.Equal(("something else", (string?)null), (assets[1].Status, assets[1].StatusOptionId));
    }

    [Fact]
    public async Task A_status_name_is_written_as_the_id_of_its_option()
    {
        var (client, handler, _) = TestConfig.Client(r =>
        {
            if (Templates(r) is { } t) return t;
            if (r.Uri.AbsolutePath.EndsWith("/dropdowns/lifecycle")) return StubHandler.Json(LifecycleOptions);
            if (r.Method == HttpMethod.Get) return StubHandler.Json("""{"id":"a1","data":{"name":"NB-1","lifecycle":{"id":"opt-1","name":"In use"}}}""");
            return StubHandler.Json("""{"id":"a1"}""");
        }, new() { ["statusFieldId"] = "lifecycle" });

        await client.SetStatusAsync("a1", "inactive", CancellationToken.None);
        await client.SetStatusAsync("a1", "opt-3", CancellationToken.None); // an option ID entered by hand still works

        var posts = handler.Requests.Where(r => r.Method == HttpMethod.Post).Select(r => JsonNode.Parse(r.Body!)!.AsObject()).ToList();
        Assert.Equal(["opt-2", "opt-3"], posts.Select(p => p["lifecycle"]!.GetValue<string>()));
    }

    [Fact]
    public async Task A_status_the_dropdown_does_not_offer_is_refused_before_anything_is_written()
    {
        var (client, handler, _) = TestConfig.Client(r =>
        {
            if (Templates(r) is { } t) return t;
            if (r.Uri.AbsolutePath.EndsWith("/dropdowns/lifecycle")) return StubHandler.Json(LifecycleOptions);
            if (r.Method == HttpMethod.Get) return StubHandler.Json("""{"id":"a1","data":{"name":"NB-1","archived":true}}""");
            return StubHandler.Json("""{"id":"a1"}""");
        }, new() { ["statusFieldId"] = "lifecycle" });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.SetStatusAsync("a1", "In stock", CancellationToken.None));

        Assert.Contains("no option \"In stock\"", ex.Message);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post); // not even unarchived
    }

    [Fact]
    public async Task The_default_status_field_is_written_as_text()
    {
        var (client, handler, _) = TestConfig.Client(r =>
            r.Method == HttpMethod.Get ? StubHandler.Json("""{"id":"a1","data":{"name":"NB-1"}}""") : StubHandler.Json("""{"id":"a1"}"""));

        await client.SetStatusAsync("a1", "IMPACTED", CancellationToken.None);

        Assert.DoesNotContain(handler.Requests, r => r.Uri.AbsolutePath.Contains("/dropdowns/"));
        var post = Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.Equal("IMPACTED", JsonNode.Parse(post.Body!)!["@status"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_word_true_stays_text_in_a_text_field_and_is_a_boolean_in_a_boolean_field()
    {
        var (client, handler, _) = TestConfig.Client(r => Templates(r) ?? StubHandler.Json("""{"id":"new-1"}"""));

        await client.UpdateAssetAsync("a1", new Dictionary<string, string?> { ["comment"] = "true", ["in_use"] = "false", ["unknown_field"] = "true" }, CancellationToken.None);
        await client.CreateAssetAsync("tpl-1", "NB-1", new Dictionary<string, string?> { ["comment"] = "false", ["in_use"] = "true" }, CancellationToken.None);

        var posts = handler.Requests.Where(r => r.Method == HttpMethod.Post).Select(r => JsonNode.Parse(r.Body!)!.AsObject()).ToList();
        Assert.Equal("true", posts[0]["comment"]!.GetValue<string>());
        Assert.False(posts[0]["in_use"]!.GetValue<bool>());
        Assert.True(posts[0]["unknown_field"]!.GetValue<bool>()); // no definition: as before
        Assert.Equal("false", posts[1]["comment"]!.GetValue<string>());
        Assert.True(posts[1]["in_use"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Templates_are_not_loaded_for_a_write_without_true_or_false()
    {
        var (client, handler, _) = TestConfig.Client(_ => StubHandler.Json("{}"));

        await client.UpdateAssetAsync("a1", new Dictionary<string, string?> { ["serial"] = "S1", ["model"] = null }, CancellationToken.None);

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Field_errors_are_read_whatever_the_property_order_and_however_many()
    {
        var errors = string.Join(',', Enumerable.Range(1, 12).Select(i =>
            $$"""{"message":"Der Wert für {assetmgmt.field-{{i}}} ist ungültig: \"x\"","fieldTitle":"Feld {{i}}","fieldName":"field-{{i}}"}"""));
        var (client, _, _) = TestConfig.Client(_ => StubHandler.Json($$"""{"errors":[{{errors}}]}""", HttpStatusCode.BadRequest));

        var ex = await Assert.ThrowsAsync<TopdeskApiException>(() => client.UpdateAssetAsync("a1", new Dictionary<string, string?> { ["field-1"] = "x" }, CancellationToken.None));

        var refused = ex.FieldErrors();
        Assert.Equal(Enumerable.Range(1, 12).Select(i => $"field-{i}"), refused.Select(e => e.Field));
        Assert.Equal("Der Wert für {assetmgmt.field-12} ist ungültig: \"x\"", refused[11].Message);
        Assert.True(ex.ResponseExcerpt!.Length <= 600); // the excerpt alone would have lost most of them
    }

    [Fact]
    public void Field_errors_from_an_excerpt_accept_message_before_field_name()
    {
        var ex = new TopdeskApiException(HttpStatusCode.BadRequest, "POST", "/tas/api/assetmgmt/assets",
            """{"errors":[{"message":"m1","fieldName":"f1"},{"fieldName":"f2"},{"message":"cut off""");

        Assert.Equal([("f1", (string?)"m1"), ("f2", null)], ex.FieldErrors());
    }

    // ------------------------------------------------------------------ connection test

    [Fact]
    public async Task Connection_test_passes_the_callers_cancellation_on()
    {
        using var cts = new CancellationTokenSource();
        var handler = new StubHandler(_ => { cts.Cancel(); throw new TaskCanceledException(); });
        var client = new TopdeskClient(new HttpClient(handler), TestConfig.Topdesk(), new TopdeskRequestThrottle(1000, 4));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.TestAsync(cts.Token));
    }

    [Fact]
    public async Task Connection_test_reports_a_timeout_as_a_failed_test()
    {
        var handler = new StubHandler(_ => throw new TaskCanceledException("The request timed out."));
        var client = new TopdeskClient(new HttpClient(handler), TestConfig.Topdesk(), new TopdeskRequestThrottle(1000, 4));

        var result = await client.TestAsync(CancellationToken.None);

        Assert.False(result.Ok);
    }

    // ------------------------------------------------------------------ incident text

    [Fact]
    public void Incident_text_that_grows_when_encoded_keeps_the_truncation_and_attachment_notices()
    {
        // Line breaks become <br>, umlauts and quotes become entities: far more than 20'000 characters once encoded.
        var body = string.Join("\n", Enumerable.Range(0, 1500).Select(i => $"Gerät {i:0000}: \"Lüfter\" <defekt> & überhitzt"));
        Assert.True(body.Length > TopdeskIncidentNotifier.MaxRequestLength);
        var message = new NotificationMessage(AlertType.Anomaly, "s", "<p>h</p>", body, ["a@example.ch"], [("report.csv", [1], "text/csv")]);

        var request = new TopdeskIncidentNotifier().BuildRequest(message, new TopdeskIncidentOptions());
        var sent = TopdeskClient.BuildIncidentPayload(request)["request"]!.GetValue<string>();

        Assert.True(sent.Length <= TopdeskIncidentNotifier.MaxRequestLength, $"encoded length {sent.Length}");
        Assert.EndsWith("1 attachment(s) not transferred to TOPdesk (report.csv). See the e-mail or the TopFeed alerts page.", sent);
        Assert.Contains("[truncated, see TopFeed alerts page]", sent);
        Assert.StartsWith("Ger&#228;t 0000", sent);
        // The budget is used: no more than one line's worth of room is left.
        Assert.True(sent.Length > TopdeskIncidentNotifier.MaxRequestLength - 100, $"encoded length {sent.Length}");
    }

    [Fact]
    public void Short_text_under_the_plain_limit_but_over_it_when_encoded_is_truncated_too()
    {
        var body = new string('\n', 6000); // 6'000 characters, 24'000 as <br>
        var message = new NotificationMessage(AlertType.Anomaly, "s", "h", body, ["a@example.ch"]);

        var request = new TopdeskIncidentNotifier().BuildRequest(message, new TopdeskIncidentOptions());
        var sent = TopdeskClient.BuildIncidentPayload(request)["request"]!.GetValue<string>();

        Assert.True(sent.Length <= TopdeskIncidentNotifier.MaxRequestLength);
        Assert.EndsWith("[truncated, see TopFeed alerts page]", sent);
    }

    [Fact]
    public void Text_within_the_limit_is_sent_whole()
    {
        var message = new NotificationMessage(AlertType.Anomaly, "s", "h", "Zeile 1\r\nZeile 2", ["a@example.ch"]);

        var request = new TopdeskIncidentNotifier().BuildRequest(message, new TopdeskIncidentOptions());

        Assert.Equal("Zeile 1\r\nZeile 2", request.Request);
        Assert.Equal("Zeile 1<br>Zeile 2", TopdeskClient.BuildIncidentPayload(request)["request"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------ throttle

    private static Task<HttpResponseMessage> Ok(CancellationToken _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));

    [Fact]
    public async Task A_429_makes_the_other_requests_of_the_integration_wait_too()
    {
        var waits = new List<TimeSpan>();
        using var throttle = new TopdeskRequestThrottle(1000, 4, delay: (d, _) => { lock (waits) waits.Add(d); return Task.CompletedTask; });
        var first = true;
        await throttle.SendAsync(_ =>
        {
            if (!first) return Ok(_);
            first = false;
            var busy = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            busy.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return Task.FromResult(busy);
        }, CancellationToken.None);
        // The request that got the 429 waited exactly once (the test delay returns at once, so the pause is still on).
        Assert.Equal([TimeSpan.FromSeconds(30)], waits);

        var sentAfterWait = false;
        await throttle.SendAsync(ct => { sentAfterWait = waits.Count == 2; return Ok(ct); }, CancellationToken.None);

        Assert.True(sentAfterWait, "the second request was sent without waiting for the pause");
        Assert.InRange(waits[1], TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30));
    }

    /// <summary>Answers 429 (retry at once) the first time, then 200.</summary>
    private static Func<CancellationToken, Task<HttpResponseMessage>> BusyOnce()
    {
        var first = true;
        return _ =>
        {
            var response = new HttpResponseMessage(first ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK);
            if (first) response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            first = false;
            return Task.FromResult(response);
        };
    }

    [Fact]
    public async Task Replaced_throttle_hands_requests_to_the_current_one_and_the_429_count_is_kept()
    {
        using var registry = new TopdeskThrottleRegistry();
        var old = registry.Get(TestConfig.Topdesk(new() { ["requestsPerSecond"] = "50" }));
        await old.SendAsync(BusyOnce(), CancellationToken.None);
        Assert.Equal(1, registry.Responses);

        var current = registry.Get(TestConfig.Topdesk(new() { ["requestsPerSecond"] = "100" }));
        Assert.NotSame(old, current);

        // The old instance released its limiters (nothing was in flight). A run that still holds it keeps working,
        // through the limits of the current one.
        var response = await old.SendAsync(Ok, CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await old.SendAsync(BusyOnce(), CancellationToken.None);
        Assert.Equal(1, old.ThrottledResponses);
        Assert.Equal(1, current.ThrottledResponses);
        Assert.Equal(2, registry.Responses);
    }

    [Fact]
    public async Task Replaced_throttle_lets_a_request_in_flight_finish_on_its_own_limiters()
    {
        using var registry = new TopdeskThrottleRegistry();
        var old = registry.Get(TestConfig.Topdesk(new() { ["requestsPerSecond"] = "50" }));
        var release = new TaskCompletionSource<HttpResponseMessage>();
        var calls = 0;
        // First attempt hangs until released and answers 429; the retry then needs the old limiters once more.
        var inFlight = old.SendAsync(_ => ++calls == 1 ? release.Task : Ok(_), CancellationToken.None);

        registry.Get(TestConfig.Topdesk(new() { ["requestsPerSecond"] = "100" }));
        var busy = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        busy.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
        release.SetResult(busy);

        Assert.Equal(HttpStatusCode.OK, (await inFlight.WaitAsync(TimeSpan.FromSeconds(5))).StatusCode);
        Assert.Equal(2, calls);
    }

    // ------------------------------------------------------------------ SMTP addresses

    [Theory]
    [InlineData("topfeed")]
    [InlineData("topfeed@")]
    [InlineData("@example.ch")]
    [InlineData("")]
    [InlineData("a@example.ch, b@example.ch")]
    [InlineData("topfeed@example.ch\r\nBcc: x@example.com")]
    public void Sender_without_a_full_address_is_refused_with_a_clear_message(string from)
    {
        var message = new NotificationMessage(AlertType.Anomaly, "s", "h", "t", ["a@example.ch"]);

        var ex = Assert.Throws<InvalidOperationException>(() => SmtpEmailSender.BuildMimeMessage(message, new SmtpSettings { Host = "smtp", From = from }, out _));

        Assert.Contains("sender address (From)", ex.Message);
    }

    [Fact]
    public void Recipients_without_a_domain_are_skipped_and_named_senders_are_accepted()
    {
        var message = new NotificationMessage(AlertType.Anomaly, "s", "h", "t", ["helpdesk", "ops@example.ch", "admin@"]);

        var mime = SmtpEmailSender.BuildMimeMessage(message, new SmtpSettings { Host = "smtp", From = "TopFeed <topfeed@example.ch>" }, out var skipped);

        Assert.Equal(["ops@example.ch"], mime.To.Mailboxes.Select(m => m.Address));
        Assert.Equal(["helpdesk", "admin@"], skipped);
        Assert.Equal("topfeed@example.ch", mime.From.Mailboxes.Single().Address);
    }
}

/// <summary>Archiving and deleting assets: the bodies TOPdesk expects.</summary>
public class TopdeskAssetRemovalTests
{
    private static TopdeskClient Client(StubHandler handler) =>
        new(new HttpClient(handler), TestConfig.Topdesk(), new TopdeskRequestThrottle(1000, 4));

    [Fact]
    public async Task Delete_sends_the_ids_as_unids_and_checks_that_the_asset_is_gone()
    {
        var gone = false;
        var handler = new StubHandler(r =>
        {
            if (r.Uri.AbsolutePath == "/tas/api/assetmgmt/assets/delete") { gone = true; return StubHandler.Json("{}"); }
            return gone ? StubHandler.Json("{}", HttpStatusCode.NotFound) : StubHandler.Json("""{"data":{"id":"a1"}}""");
        });
        await Client(handler).DeleteAssetAsync("a1", CancellationToken.None);
        var post = Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.Equal("a1", JsonNode.Parse(post.Body!)!["unids"]![0]!.GetValue<string>());
    }

    [Fact]
    public async Task Delete_that_TOPdesk_did_not_do_fails()
    {
        var handler = new StubHandler(r => r.Uri.AbsolutePath == "/tas/api/assetmgmt/assets/delete"
            ? StubHandler.Json("{}") : StubHandler.Json("""{"data":{"id":"a1"}}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Client(handler).DeleteAssetAsync("a1", CancellationToken.None));
    }

    [Fact]
    public async Task Archive_sends_the_reason_and_says_what_to_do_without_one()
    {
        var handler = new StubHandler(r => r.Body?.Contains("reasonId") == true
            ? StubHandler.Json("{}")
            : StubHandler.Json("""{"pageErrorTitle":"Fehlerhafte Anfrage","pageError":"reasonId is missing"}""", HttpStatusCode.BadRequest));
        var client = Client(handler);
        await client.ArchiveAssetAsync("a1", "reason-1", CancellationToken.None);
        Assert.Equal("reason-1", JsonNode.Parse(handler.Requests.First().Body!)!["reasonId"]!.GetValue<string>());
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ArchiveAssetAsync("a1", null, CancellationToken.None));
        Assert.Contains("Archiving reason", ex.Message);
    }

    [Fact]
    public async Task Archiving_reasons_are_read_from_TOPdesk()
    {
        var handler = new StubHandler(r => r.Uri.AbsolutePath == "/tas/api/archiving-reasons"
            ? StubHandler.Json("""[{"id":"r2","name":"Replaced"},{"id":"r1","name":"No longer in use"}]""") : StubHandler.Json("{}", HttpStatusCode.NotFound));
        var reasons = await Client(handler).GetArchivingReasonsAsync(CancellationToken.None);
        Assert.Equal(["r1", "r2"], reasons.Select(r => r.Id));
    }

    /// <summary>The answer of GET assetLinks: "type" is the name of the template, the direction is "linkType".</summary>
    private const string HostLinks = """
        [{"linkId":"l1","linkType":"child","assetId":"vm-1","name":"VM-1","type":"Virtual server"},
         {"linkId":"l2","linkType":"child","assetId":"vm-1","name":"VM-1","type":"Virtual server","capabilityId":"c1"},
         {"linkId":"l3","linkType":"child","assetId":"vm-2","name":"VM-2","type":"Virtual server"},
         {"linkId":"l4","linkType":"parent","assetId":"vm-1","name":"VM-1","type":"Virtual server"}]
        """;

    [Fact]
    public async Task A_parent_child_link_that_exists_is_found_and_removed_by_its_id()
    {
        var handler = new StubHandler(r => StubHandler.Json(r.Method == HttpMethod.Get ? HostLinks : "{}"));
        var client = Client(handler);
        await client.LinkAsync("host-1", "vm-1", CancellationToken.None);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);   // it is there already
        await client.UnlinkAsync("host-1", "vm-1", CancellationToken.None);
        Assert.Equal("/tas/api/assetmgmt/assetLinks/l1", Assert.Single(handler.Requests, r => r.Method == HttpMethod.Delete).Uri.AbsolutePath);
        await client.LinkAsync("host-1", "vm-3", CancellationToken.None);
        Assert.Equal("vm-3", JsonNode.Parse(Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post).Body!)!["targetId"]!.GetValue<string>());
    }

    [Fact]
    public async Task All_links_of_a_type_are_set_in_one_call_and_refused_assets_are_returned()
    {
        var handler = new StubHandler(r => r.Uri.AbsolutePath.EndsWith("/capabilities", StringComparison.Ordinal)
            ? StubHandler.Json("""{"dataSet":[{"id":"t2","text":"Uses"},{"id":"t1","text":"Installed on","archived":false},{"id":"t0","text":"Old","archived":true}]}""")
            : StubHandler.Json("""{"modified":true,"linkErrors":[{"id":"d2","errorCode":"value_unknown"}],"unlinkErrors":[]}"""));
        var client = Client(handler);
        Assert.Equal([("t1", "Installed on"), ("t2", "Uses")], await client.GetLinkTypesAsync(CancellationToken.None));
        Assert.Equal(["d2"], await client.SetLinksAsync("sw-1", "t1", ["d1", "d2"], CancellationToken.None));
        var put = Assert.Single(handler.Requests, r => r.Method == HttpMethod.Put);
        Assert.Equal("/tas/api/assetmgmt/import/assets/sw-1/links/outgoing/t1", put.Uri.AbsolutePath);
        Assert.Equal("""{"ids":["d1","d2"]}""", put.Body);
    }

    [Fact]
    public async Task The_links_of_one_type_are_read_without_the_others()
    {
        var handler = new StubHandler(_ => StubHandler.Json(HostLinks));
        Assert.Equal(["vm-1"], await Client(handler).GetLinksAsync("host-1", "c1", CancellationToken.None));
        Assert.Equal("?sourceId=host-1&capabilityId=c1", Assert.Single(handler.Requests).Uri.Query);
    }
}
