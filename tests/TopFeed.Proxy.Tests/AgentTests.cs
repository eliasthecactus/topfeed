using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using TopFeed.Proxy.Agents;

namespace TopFeed.Proxy.Tests;

public sealed class AgentTests
{
    private readonly FakeTopFeed _topfeed = new();

    private static HttpRequestMessage Request(HttpMethod method, string path, HttpContent? body = null)
    {
        var r = new HttpRequestMessage(method, path) { Content = body };
        r.Headers.Add(ProxyHost.AddressHeader, "192.168.77.21");
        r.Headers.Add("X-Agent-Id", "agent-1");
        r.Headers.Add("X-Agent-Secret", "own");
        r.Headers.Add("X-Forwarded-For", "1.2.3.4");
        r.Headers.Add(ProxyProtocol.AgentAddressHeader, "1.2.3.4");
        r.Headers.Add(ProxyProtocol.SecretHeader, "forged");
        r.Headers.Add("Cookie", "a=b");
        return r;
    }

    [Fact]
    public async Task Requests_of_agents_go_to_TopFeed_with_the_address_of_the_device()
    {
        await using var proxy = new ProxyHost(_topfeed);
        using var http = proxy.Browser();
        await proxy.ConnectAsync();
        using (var off = await http.SendAsync(Request(HttpMethod.Post, "/api/v1/agent/checkin", new StringContent("{}")))) Assert.Equal(HttpStatusCode.ServiceUnavailable, off.StatusCode);
        Assert.Empty(_topfeed.Requests);
        await proxy.Connection.SaveAgentsAsync(true, "https://proxy.ot.example.ch", "admin");

        _topfeed.Instead = r =>
        {
            var answer = new HttpResponseMessage(HttpStatusCode.Accepted) { Content = JsonContent.Create(new { status = "taken" }) };
            answer.Headers.Add("X-TopFeed-Signature", "signed");
            answer.Headers.Add("Set-Cookie", "c=d");
            return answer;
        };
        using var on = await http.SendAsync(Request(HttpMethod.Post, "/api/v1/agent/checkin?x=1", JsonContent.Create(new { hostname = "PC" })));
        Assert.Equal((HttpStatusCode.Accepted, "{\"status\":\"taken\"}"), (on.StatusCode, await on.Content.ReadAsStringAsync()));
        Assert.Equal("signed", on.Headers.GetValues("X-TopFeed-Signature").Single());
        Assert.False(on.Headers.Contains("Set-Cookie"));
        var asked = Assert.Single(_topfeed.Requests);
        Assert.Equal(("POST", "/api/v1/proxy/agents/api/v1/agent/checkin?x=1", "{\"hostname\":\"PC\"}"), (asked.Method, asked.Path, System.Text.Encoding.UTF8.GetString(asked.Body)));
        Assert.Equal((proxy.Connection.Secret, "192.168.77.21", "agent-1", "own"), (asked.Headers[ProxyProtocol.SecretHeader], asked.Headers[ProxyProtocol.AgentAddressHeader], asked.Headers["X-Agent-Id"], asked.Headers["X-Agent-Secret"]));
        Assert.All(["Cookie", "X-Forwarded-For"], h => Assert.False(asked.Headers.ContainsKey(h)));
        Assert.Equal(("192.168.77.21", 202), (proxy.Services.GetRequiredService<AgentForwarder>().Seen.Single().Address, proxy.Services.GetRequiredService<AgentForwarder>().Seen.Single().LastAnswer));
    }

    [Theory]
    [InlineData("GET", "/api/v1/agent/checkin")]
    [InlineData("POST", "/api/v1/ingest/other")]
    [InlineData("GET", "/api/v1/agent/extensions/a/b")]
    [InlineData("GET", "/api/v1/agent/extensions/")]
    [InlineData("GET", "/api/v1/agent/extensions/%2e%2e%2fx")]
    [InlineData("GET", "/api/v1/agent/extensions/..%2F..%2F..%2F..%2Flogin")]
    [InlineData("GET", "/api/v1/agent/extensions/a%5Cb")]
    [InlineData("GET", "/api/v1/agent/extensions/a%0Ab")]
    [InlineData("GET", "/api/v1/agent/extensions/a;b")]
    [InlineData("POST", "/api/v1/proxy/checkin")]
    [InlineData("GET", "/agent/unix/")]
    [InlineData("GET", "/api/v1/health")]
    public async Task Nothing_else_of_TopFeed_can_be_reached(string method, string path)
    {
        await using var proxy = new ProxyHost(_topfeed);
        await proxy.ConnectAsync();
        await proxy.Connection.SaveAgentsAsync(true, "https://proxy.ot.example.ch", "admin");
        using var http = proxy.Browser();
        using var answer = await http.SendAsync(Request(new(method), path));
        Assert.Empty(_topfeed.Requests);
    }

    [Theory]
    [InlineData("POST", "/api/v1/agent/enroll")]
    [InlineData("POST", "/api/v1/agent/checkin")]
    [InlineData("POST", "/api/v1/ingest/device")]
    [InlineData("GET", "/agent/windows")]
    [InlineData("GET", "/agent/unix")]
    [InlineData("GET", "/agent/topfeed-agent.ps1")]
    [InlineData("GET", "/agent/topfeed-agent.sh")]
    [InlineData("GET", "/api/v1/agent/extensions/disk_health-2")]
    public async Task Everything_an_agent_asks_for_gets_through(string method, string path)
    {
        await using var proxy = new ProxyHost(_topfeed);
        await proxy.ConnectAsync();
        await proxy.Connection.SaveAgentsAsync(true, "https://proxy.ot.example.ch", "admin");
        _topfeed.Instead = _ => new(HttpStatusCode.OK) { Content = new StringContent("ok") };
        using var http = proxy.Browser();
        using var answer = await http.SendAsync(Request(new(method), path, method == "POST" ? new StringContent("{}") : null));
        Assert.Equal((HttpStatusCode.OK, "ok"), (answer.StatusCode, await answer.Content.ReadAsStringAsync()));
        Assert.Equal(ProxyProtocol.Agents + path, Assert.Single(_topfeed.Requests).Path);
    }

    [Fact]
    public async Task An_agent_waits_when_TopFeed_is_not_there()
    {
        await using var proxy = new ProxyHost(_topfeed);
        await proxy.ConnectAsync();
        await proxy.Connection.SaveAgentsAsync(true, "https://proxy.ot.example.ch", "admin");
        using var http = proxy.Browser();
        foreach (var instead in new Func<FakeTopFeed.Asked, HttpResponseMessage?>[] { _ => throw new HttpRequestException("down"), _ => new(HttpStatusCode.Redirect) { Headers = { Location = new("https://elsewhere.example.ch") } } })
        {
            _topfeed.Instead = instead;
            using var answer = await http.SendAsync(Request(HttpMethod.Post, "/api/v1/ingest/device", new StringContent("{}")));
            Assert.Equal((HttpStatusCode.BadGateway, (Uri?)null), (answer.StatusCode, answer.Headers.Location));
        }
        // What TopFeed says about the agent itself gets through.
        _topfeed.Instead = _ => new(HttpStatusCode.Unauthorized);
        using var refused = await http.SendAsync(Request(HttpMethod.Post, "/api/v1/ingest/device", new StringContent("{}")));
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }
}
