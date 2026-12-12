using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Azure.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Novell.Directory.Ldap;
using Novell.Directory.Ldap.Controls;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.ActiveDirectory;
using TopFeed.Infrastructure.Sources.Common;
using TopFeed.Infrastructure.Sources.CrowdStrike;
using TopFeed.Infrastructure.Sources.Intune;
using TopFeed.Infrastructure.Sources.Splashtop;
using TopFeed.Infrastructure.Sources.VCenter;

namespace TopFeed.Sources.Tests;

/// <summary>Timeouts while reading bodies, honest "incomplete" results, referrals, session renewal, CSV layout.</summary>
public class SourceHardeningTests
{
    static SourceHardeningTests() => HttpSend.Delay = (_, _) => Task.CompletedTask;

    // ------------------------------------------------------------------ body read timeout

    /// <summary>Delivers a few bytes, then never answers again (a connection that stalls in the middle of a body).</summary>
    private sealed class StallingStream(byte[] head) : Stream
    {
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_position < head.Length)
            {
                var n = Math.Min(buffer.Length, head.Length - _position);
                head.AsMemory(_position, n).CopyTo(buffer);
                _position += n;
                return n;
            }
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
    }

    [Fact]
    public async Task A_body_that_stalls_fails_as_a_source_error_not_as_a_cancellation()
    {
        await using var stream = new TimeoutReadStream(new StallingStream("{\"a\":"u8.ToArray()), "Test read",
            idle: TimeSpan.FromMilliseconds(100), total: TimeSpan.FromMinutes(1), CancellationToken.None);

        var ex = await Assert.ThrowsAsync<SourceApiException>(async () =>
            await System.Text.Json.JsonDocument.ParseAsync(stream, cancellationToken: CancellationToken.None));

        Assert.Contains("timed out while reading the response body", ex.Message);
    }

    [Fact]
    public async Task A_slow_body_is_cut_off_by_the_total_time_limit()
    {
        await using var stream = new TimeoutReadStream(new StallingStream([1, 2, 3]), "Download",
            idle: TimeSpan.FromMinutes(1), total: TimeSpan.FromMilliseconds(100), CancellationToken.None);
        var buffer = new byte[1];
        Assert.Equal(1, await stream.ReadAsync(buffer));

        await Task.Delay(150);

        await Assert.ThrowsAsync<SourceApiException>(async () => await stream.ReadExactlyAsync(buffer));
    }

    [Fact]
    public async Task Cancelling_the_caller_during_a_body_read_stays_a_cancellation()
    {
        using var cts = new CancellationTokenSource();
        await using var stream = new TimeoutReadStream(new StallingStream([]), "Test read", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), cts.Token);
        var read = stream.ReadAsync(new byte[1], cts.Token).AsTask();

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
    }

    // ------------------------------------------------------------------ CrowdStrike

    private static IntegrationConfig Falcon(string? softwareFilter = null)
    {
        var settings = new Dictionary<string, string> { ["baseUrl"] = "api.eu-1.crowdstrike.com", ["clientId"] = "cid", ["includeSoftware"] = "true" };
        if (softwareFilter is not null) settings["softwareFilter"] = softwareFilter;
        return new IntegrationConfig
        {
            Id = "falcon", Type = IntegrationType.CrowdStrike, Name = "Falcon", Settings = settings,
            Secrets = new Dictionary<string, string> { ["clientSecret"] = "topsecret" },
        };
    }

    private static FakeHandler FalconHandler() => new FakeHandler()
        .Json("POST", "/oauth2/token", """{ "access_token": "tok-1", "expires_in": 1799 }""")
        .Json("GET", "/devices/queries/devices-scroll/v1", """{ "meta": { "pagination": { "offset": "", "total": 1 } }, "resources": ["aid1"] }""")
        .Json("GET", "/devices/queries/devices-hidden/v1", """{ "meta": { "pagination": { "total": 0 } }, "resources": [] }""")
        .Json("POST", "/devices/entities/devices/v2", """{ "resources": [ { "device_id": "aid1", "hostname": "NB-1001" } ] }""")
        .Json("GET", "/discover/combined/applications/v1", """
            { "meta": { "pagination": {} }, "resources": [ { "id": "a", "name": "Google Chrome", "version": "131.0", "host": { "aid": "aid1" } } ] }
            """);

    [Theory]
    [InlineData(null, true)]
    [InlineData("name:'Google Chrome'", false)]
    public async Task Filtered_Discover_software_is_not_reported_as_the_complete_list(string? filter, bool complete)
    {
        var adapter = new CrowdStrikeAdapter(new FakeHttpClientFactory(FalconHandler()), new FalconTokenCache(), NullLogger<CrowdStrikeAdapter>.Instance);

        var result = await adapter.FetchAsync(Falcon(filter), CancellationToken.None);

        var software = result.Records.Single().Software!;
        Assert.Equal(["Google Chrome"], software.Items.Select(i => i.Name));
        Assert.Equal(complete, software.IsComplete);
    }

    [Fact]
    public async Task Token_request_waits_for_Retry_After_on_429()
    {
        var tokenCalls = 0;
        var handler = FalconHandler().On("POST", "/oauth2/token", _ =>
        {
            if (tokenCalls++ == 0)
            {
                var busy = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                busy.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(2));
                return busy;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{ "access_token": "tok-1", "expires_in": 1799 }""") };
        });
        var adapter = new CrowdStrikeAdapter(new FakeHttpClientFactory(handler), new FalconTokenCache(), NullLogger<CrowdStrikeAdapter>.Instance);

        var test = await adapter.TestAsync(Falcon(), CancellationToken.None);

        Assert.True(test.Ok, test.Message);
        Assert.Equal(2, tokenCalls);
    }

    [Fact]
    public async Task Hidden_hosts_are_read_to_the_total_when_the_server_caps_the_page_size()
    {
        var handler = FalconHandler()
            .Json("GET", "/devices/queries/devices-hidden/v1?limit=5000&offset=0", """{ "meta": { "pagination": { "total": 2 } }, "resources": ["aid8"] }""")
            .Json("GET", "/devices/queries/devices-hidden/v1?limit=5000&offset=1", """{ "meta": { "pagination": { "total": 2 } }, "resources": ["aid9"] }""")
            .On("POST", "/devices/entities/devices/v2", req =>
            {
                var body = req.Content!.ReadAsStringAsync().Result;
                var json = body.Contains("aid8")
                    ? """{ "resources": [ { "device_id": "aid8", "hostname": "OLD-8" }, { "device_id": "aid9", "hostname": "OLD-9" } ] }"""
                    : """{ "resources": [ { "device_id": "aid1", "hostname": "NB-1001" } ] }""";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            });
        var adapter = new CrowdStrikeAdapter(new FakeHttpClientFactory(handler), new FalconTokenCache(), NullLogger<CrowdStrikeAdapter>.Instance);

        var result = await adapter.FetchAsync(Falcon(), CancellationToken.None);

        Assert.Equal(["aid8", "aid9"], result.Records.Where(r => r.Disabled is not null).Select(r => r.RecordId).Order());
    }

    // ------------------------------------------------------------------ Intune

    private sealed class CountingCredential : TokenCredential
    {
        public List<string?> Claims { get; } = [];
        public override AccessToken GetToken(TokenRequestContext context, CancellationToken ct)
        {
            Claims.Add(context.Claims);
            return new AccessToken("tok-" + Claims.Count, DateTimeOffset.UtcNow.AddHours(1));
        }
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext context, CancellationToken ct) => new(GetToken(context, ct));
    }

    private sealed class FixedCredentialFactory(TokenCredential credential) : IGraphCredentialFactory
    {
        public TokenCredential Create(IntegrationConfig config) => credential;
    }

    private static IntegrationConfig Intune() => new()
    {
        Id = "intune", Type = IntegrationType.Intune, Name = "Intune",
        Settings = new Dictionary<string, string> { ["tenantId"] = "t", ["clientId"] = "c" },
    };

    private const string DevicePage = """
        { "@odata.nextLink": "https://graph.microsoft.com/v1.0/deviceManagement/managedDevices?$skiptoken=abc",
          "value": [ { "id": "11111111-aaaa-bbbb-cccc-000000000001", "deviceName": "NB-1001" } ] }
        """;

    [Fact]
    public async Task Intune_list_cut_off_by_the_page_cap_is_incomplete_with_a_warning()
    {
        var handler = new FakeHandler().Json("GET", "/v1.0/deviceManagement/managedDevices", DevicePage);
        var adapter = new IntuneAdapter(new FakeHttpClientFactory(handler), new FixedCredentialFactory(new CountingCredential()), NullLogger<IntuneAdapter>.Instance) { MaxPages = 1 };

        var result = await adapter.FetchAsync(Intune(), CancellationToken.None);

        Assert.False(result.IsComplete);
        Assert.Single(result.Records);
        Assert.Contains(result.Warnings, w => w.Contains("not complete"));
    }

    [Fact]
    public async Task Graph_request_is_repeated_once_with_a_new_token_after_401()
    {
        var calls = 0;
        var handler = new FakeHandler().On("GET", "/v1.0/deviceManagement/managedDevices", _ =>
        {
            if (calls++ > 0) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{ "value": [] }""") };
            var denied = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            // Continuous access evaluation: Graph asks for a token with these claims.
            var claims = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"access_token":{"nbf":{"essential":true,"value":"1"}}}"""));
            denied.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Bearer", $"realm=\"\", error=\"insufficient_claims\", claims=\"{claims}\""));
            return denied;
        });
        var credential = new CountingCredential();
        var adapter = new IntuneAdapter(new FakeHttpClientFactory(handler), new FixedCredentialFactory(credential), NullLogger<IntuneAdapter>.Instance);

        var test = await adapter.TestAsync(Intune(), CancellationToken.None);

        Assert.True(test.Ok, test.Message);
        Assert.Equal(2, credential.Claims.Count);
        Assert.Null(credential.Claims[0]);
        Assert.Contains("nbf", credential.Claims[1]);
        Assert.Equal("Bearer tok-2", handler.Requests[1].Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Graph_401_twice_is_reported_as_failure()
    {
        var handler = new FakeHandler().Status("GET", "/v1.0/deviceManagement/managedDevices", HttpStatusCode.Unauthorized);
        var adapter = new IntuneAdapter(new FakeHttpClientFactory(handler), new FixedCredentialFactory(new CountingCredential()), NullLogger<IntuneAdapter>.Instance);

        var test = await adapter.TestAsync(Intune(), CancellationToken.None);

        Assert.False(test.Ok);
        Assert.Contains("401", test.Message);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public void Credential_of_the_running_sync_survives_a_connection_test_with_other_values()
    {
        using var factory = new GraphCredentialFactory();
        IntegrationConfig With(string secret) => new()
        {
            Id = "intune", Type = IntegrationType.Intune, Name = "Intune",
            Settings = new Dictionary<string, string> { ["tenantId"] = "11111111-1111-1111-1111-111111111111", ["clientId"] = "22222222-2222-2222-2222-222222222222" },
            Secrets = new Dictionary<string, string> { ["clientSecret"] = secret },
        };

        var live = factory.Create(With("live-secret"));
        var edited = factory.Create(With("edited-secret"));

        Assert.NotSame(live, edited);
        Assert.Same(live, factory.Create(With("live-secret")));
        Assert.Same(edited, factory.Create(With("edited-secret")));
    }

    // ------------------------------------------------------------------ Splashtop

    private static IntegrationConfig SplashtopCsv(string path) => new()
    {
        Id = "st", Type = IntegrationType.Splashtop, Name = "Splashtop", Settings = new Dictionary<string, string> { ["csvPath"] = path },
    };

    [Fact]
    public async Task Splashtop_list_cut_off_by_the_page_cap_is_incomplete_with_a_warning()
    {
        var handler = new FakeHandler()
            .Json("GET", "/api/open/v1/teams/42/computers?page=1&per_page=1", """{ "data": [ { "client_id": "st-1", "name": "NB-1" } ] }""")
            .Json("GET", "/api/open/v1/teams/42/computers?page=2&per_page=1", """{ "data": [ { "client_id": "st-2", "name": "NB-2" } ] }""")
            .Json("GET", "/api/open/v1/teams/42/computers?page=3&per_page=1", """{ "data": [ { "client_id": "st-3", "name": "NB-3" } ] }""");
        var adapter = new SplashtopAdapter(new FakeHttpClientFactory(handler), NullLogger<SplashtopAdapter>.Instance) { MaxPages = 2 };
        var config = new IntegrationConfig
        {
            Id = "st", Type = IntegrationType.Splashtop, Name = "Splashtop",
            Settings = new Dictionary<string, string> { ["teamId"] = "42", ["pageSize"] = "1" },
            Secrets = new Dictionary<string, string> { ["apiToken"] = "tok" },
        };

        var result = await adapter.FetchAsync(config, CancellationToken.None);

        Assert.False(result.IsComplete);
        Assert.Equal(2, result.Records.Count);
        Assert.Contains(result.Warnings, w => w.Contains("not complete"));
    }

    [Fact]
    public async Task Splashtop_csv_with_semicolons_is_read()
    {
        var path = Path.Combine(Path.GetTempPath(), $"splashtop-semicolon-{Guid.NewGuid():N}.csv");
        await File.WriteAllTextAsync(path, "Computer Name;Client ID;OS;Status\nNB-1001;st-1;Windows 11;Offline\n\"PC; 2\";st-2;Windows 10, 22H2;Online\n");
        try
        {
            var adapter = new SplashtopAdapter(new FakeHttpClientFactory(new FakeHandler()), NullLogger<SplashtopAdapter>.Instance);

            var result = await adapter.FetchAsync(SplashtopCsv(path), CancellationToken.None);

            Assert.True(result.IsComplete);
            Assert.Equal(2, result.Records.Count);
            Assert.Equal("PC; 2", result.Records.Single(r => r.RecordId == "st-2").Field(FieldKeys.Hostname));
            Assert.Equal("Windows 10, 22H2", result.Records.Single(r => r.RecordId == "st-2").Field(FieldKeys.OsName));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Splashtop_csv_with_an_unknown_layout_fails_instead_of_returning_an_empty_list()
    {
        var path = Path.Combine(Path.GetTempPath(), $"splashtop-layout-{Guid.NewGuid():N}.csv");
        await File.WriteAllTextAsync(path, "Rechner|Kennung\nNB-1001|st-1\nNB-1002|st-2\n");
        try
        {
            var adapter = new SplashtopAdapter(new FakeHttpClientFactory(new FakeHandler()), NullLogger<SplashtopAdapter>.Instance);

            var ex = await Assert.ThrowsAsync<SourceApiException>(() => adapter.FetchAsync(SplashtopCsv(path), CancellationToken.None));

            Assert.Contains("2 rows but no computer", ex.Message);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("a,b,c", ',')]
    [InlineData("a;b;c", ';')]
    [InlineData("a\tb\tc", '\t')]
    [InlineData("\"Name, long\";ID;OS", ';')]
    [InlineData("single", ',')]
    [InlineData(null, ',')]
    public void Csv_delimiter_is_taken_from_the_header(string? header, char expected) =>
        Assert.Equal(expected, Csv.DetectDelimiter(header));

    // ------------------------------------------------------------------ vCenter

    [Fact]
    public async Task VCenter_signs_in_again_once_when_the_session_expired()
    {
        var logins = 0;
        var handler = new FakeHandler()
            .On("POST", "/api/session", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"\"session-{++logins}\"") })
            .Status("DELETE", "/api/session", HttpStatusCode.NoContent)
            .On("GET", "/api/vcenter/host", req => req.Headers.GetValues("vmware-api-session-id").Single() == "session-1"
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""[{ "host": "host-10", "name": "esx-01" }]""") });
        var adapter = new VCenterAdapter(new FakeHttpClientFactory(handler), NullLogger<VCenterAdapter>.Instance);
        var config = new IntegrationConfig
        {
            Id = "vc1", Type = IntegrationType.VCenter, Name = "vCenter 1",
            Settings = new Dictionary<string, string> { ["baseUrl"] = "https://vc.example.ch", ["username"] = "svc@vsphere.local" },
            Secrets = new Dictionary<string, string> { ["password"] = "s3cret!" },
        };

        var test = await adapter.TestAsync(config, CancellationToken.None);

        Assert.True(test.Ok, test.Message);
        Assert.Equal(2, logins);
    }

    // ------------------------------------------------------------------ Active Directory

    /// <summary>One page of a paged search as the LDAP library hands it out: references first (as exceptions), then entries.</summary>
    private sealed class FakePage(IEnumerable<object> items, byte[]? cookie, bool withControl = true) : ILdapSearchResults
    {
        private readonly Queue<object> _items = new(items);
        public LdapControl[] ResponseControls => withControl ? [new SimplePagedResultsControl(0, cookie)] : [];
        public Task<bool> HasMoreAsync(CancellationToken ct = default) => Task.FromResult(_items.Count > 0);
        public Task<LdapEntry> NextAsync(CancellationToken ct = default) =>
            _items.Dequeue() is LdapEntry entry ? Task.FromResult(entry) : Task.FromException<LdapEntry>(Referral());

        public async IAsyncEnumerator<LdapEntry> GetAsyncEnumerator(CancellationToken ct = default)
        {
            while (await HasMoreAsync(ct)) yield return await NextAsync(ct);
        }

        private static LdapReferralException Referral() => new("Search result reference received", LdapException.Referral, null);
    }

    private static readonly object Reference = new();

    [Fact]
    public async Task Paged_search_skips_references_and_reads_past_1000_entries_without_a_size_limit()
    {
        var constraintsSeen = new List<LdapSearchConstraints>();
        var pages = new Queue<FakePage>(
        [
            new FakePage(new[] { Reference, Reference }.Concat(Enumerable.Range(0, 1000).Select(i => (object)new LdapEntry($"CN=PC{i},DC=corp"))), [1]),
            new FakePage(Enumerable.Range(1000, 500).Select(i => (object)new LdapEntry($"CN=PC{i},DC=corp")), null),
        ]);

        var (entries, references) = await ActiveDirectoryAdapter.SearchPagedAsync(c =>
        {
            constraintsSeen.Add(c);
            return Task.FromResult<ILdapSearchResults>(pages.Dequeue());
        }, 1000, CancellationToken.None);

        Assert.Equal(1500, entries.Count);
        Assert.Equal(2, references);
        Assert.Equal(2, constraintsSeen.Count);
        Assert.All(constraintsSeen, c =>
        {
            Assert.False(c.ReferralFollowing); // never sends the bind credentials to a host a reference names
            Assert.Equal(0, c.MaxResults);
            Assert.Single(c.GetControls().OfType<SimplePagedResultsControl>());
        });
        Assert.Equal([1], constraintsSeen[1].GetControls().OfType<SimplePagedResultsControl>().Single().Cookie);
    }

    [Fact]
    public async Task Search_answered_only_with_a_referral_fails()
    {
        // The server does not hold the search base: no entries, no paging control, only the referral.
        var ex = await Assert.ThrowsAsync<LdapReferralException>(() => ActiveDirectoryAdapter.SearchPagedAsync(
            _ => Task.FromResult<ILdapSearchResults>(new FakePage([Reference], null, withControl: false)), 1000, CancellationToken.None));

        Assert.Equal(LdapException.Referral, ex.ResultCode);
        Assert.Contains("points to another server", AdErrors.Ldap(ex, new AdTarget("dc01", 636, LdapSecurity.Ldaps), "DC=other,DC=example"));
    }
}
