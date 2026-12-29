using System.Net;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.Common;
using TopFeed.Infrastructure.Warranties;

namespace TopFeed.Sources.Tests;

/// <summary>Lenovo's eSupport API as its documentation describes it (supportapi.lenovo.com/documentation).</summary>
public class LenovoClientTests
{
    private const string Path = "/v2.5/warranty";

    private static IntegrationConfig Config(bool demo = false) => new()
    {
        Id = "lenovo", Type = IntegrationType.Lenovo, Name = "Lenovo", UseFake = demo, Secrets = new Dictionary<string, string> { ["clientId"] = "topsecret" },
    };

    private static LenovoClient Client(FakeHandler h) => new(new FakeHttpClientFactory(h));

    private static async Task<IReadOnlyList<LenovoAnswer>> AskAsync(FakeHandler h, params LenovoDevice[] devices) => await Client(h).LookUpAsync(Config(), devices, CancellationToken.None);

    [Fact]
    public async Task Asks_for_all_serial_numbers_at_once_and_reads_the_answers_in_any_order()
    {
        var h = new FakeHandler().Json("POST", Path, """
            [ { "Serial": "PF000002", "Product": "X", "InWarranty": false, "Shipped": "2020-01-05T00:00:00Z", "Country": "CH", "UpgradeUrl": null, "Contract": null,
                "Warranty": [ { "ID": "1EZ", "Name": "1Y Depot", "Description": "d", "Type": "BASE", "Start": "2020-01-10T00:00:00Z", "End": "2021-01-09T00:00:00Z" } ] },
              { "Serial": "pf000001", "Product": "Y", "InWarranty": true, "Purchased": "2024-03-02T00:00:00Z", "Shipped": "2024-02-20T00:00:00Z",
                "Warranty": [ { "ID": "3EZ", "Name": "3Y Depot", "Type": "BASE", "Start": "2024-03-01T00:00:00Z", "End": "2027-02-28T00:00:00Z" },
                              { "ID": "5PS", "Name": "5Y Premier Support", "Type": "UPGRADE", "Start": "2024-03-01T00:00:00Z", "End": "2029-02-28T00:00:00Z" } ],
                "Contract": [ { "Contract": "C-1", "SLA": "NBD", "Status": "ACTIVE", "Start": "2025-01-01T00:00:00Z", "End": "2026-12-31T00:00:00Z" } ] } ]
            """);
        var answers = await AskAsync(h, new("PF000001", "21CB"), new("PF000002", null), new("PF000003", null));

        var request = Assert.Single(h.Requests);
        Assert.Equal(("https://supportapi.lenovo.com/v2.5/warranty", HttpMethod.Post), (request.RequestUri!.ToString(), request.Method));
        Assert.Equal("topsecret", Assert.Single(request.Headers.GetValues("ClientID")));
        Assert.Equal("application/x-www-form-urlencoded", request.Content!.Headers.ContentType!.ToString());
        Assert.Equal("Serial=PF000001,PF000002,PF000003", Assert.Single(h.Bodies)); // nothing but the serial numbers

        Assert.Equal(["PF000001", "PF000002", "PF000003"], answers.Select(a => a.Serial));
        Assert.Equal([LenovoResult.Found, LenovoResult.Found, LenovoResult.NotFound], answers.Select(a => a.Result));
        Assert.Equal([(FieldKeys.WarrantyStart, "2024-03-01"), (FieldKeys.WarrantyEnd, "2029-02-28"), (FieldKeys.WarrantyName, "5Y Premier Support"), (FieldKeys.ShippedOn, "2024-02-20")],
            answers[0].Warranty!.Fields());
        Assert.Equal(["5Y Premier Support", "3Y Depot", "Contract: NBD"], answers[0].Warranty!.Periods.Select(p => p.Name));
        Assert.Equal(["Upgrade", "Base", "Contract"], answers[0].Warranty!.Periods.Select(p => p.Type));
    }

    [Theory]
    [InlineData("""[ { "Serial": "PF000001", "ErrorCode": 100, "ErrorMessage": "Warranty data is not found" } ]""")]
    [InlineData("""[ { "Serial": "PF000001", "Code": "100" } ]""")]
    [InlineData("""{ "Serial": "PF000001", "Error": { "Code": 100, "Message": "x" } }""")]
    [InlineData("""[ { "Serial": "PF000001", "Warranty": [], "InWarranty": false } ]""")]
    [InlineData("[]")]
    public async Task A_device_Lenovo_does_not_know_is_no_error(string json) =>
        Assert.Equal(LenovoResult.NotFound, Assert.Single(await AskAsync(new FakeHandler().Json("POST", Path, json), new LenovoDevice("PF000001", "21CB"))).Result);

    [Fact]
    public async Task With_several_devices_of_one_serial_number_it_asks_again_with_the_machine_type()
    {
        var asked = 0;
        var h = new FakeHandler().On("POST", Path, _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(++asked == 1
                ? """[ { "Serial": "PF000001", "ErrorCode": 101 }, { "Serial": "PF000002", "ErrorCode": 101 } ]"""
                : """[ { "Serial": "PF000001.21CB", "Warranty": [ { "Name": "3Y", "Type": "BASE", "Start": "2024-03-01", "End": "2027-02-28" } ] } ]"""),
        });
        var answers = await AskAsync(h, new("PF000001", "21CB"), new("PF000002", null));
        Assert.Equal(["Serial=PF000001,PF000002", "Serial=PF000001.21CB"], h.Bodies);
        Assert.Equal([("PF000001", LenovoResult.Found), ("PF000002", LenovoResult.Ambiguous)], answers.Select(a => (a.Serial, a.Result)));
    }

    [Theory]
    [InlineData("""[ { "SerialNumber": "PF000001", "WarrantyEnd": "2027-02-28" } ]""")]
    [InlineData("\"maintenance\"")]
    public async Task An_answer_in_another_format_is_an_error_and_not_a_missing_warranty(string json) =>
        await Assert.ThrowsAsync<SourceApiException>(() => AskAsync(new FakeHandler().Json("POST", Path, json), new LenovoDevice("PF000001", null)));

    [Fact]
    public async Task The_connection_test_says_what_is_wrong_and_never_shows_the_client_id()
    {
        Assert.True((await Client(new FakeHandler().Json("POST", Path, """[ { "Serial": "PG01GTB2", "ErrorCode": 100 } ]""")).TestAsync(Config(), CancellationToken.None)).Ok);
        foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.NotFound })
        {
            var result = await Client(new FakeHandler().Status("POST", Path, status)).TestAsync(Config(), CancellationToken.None);
            Assert.False(result.Ok);
            Assert.Contains(((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture), result.Message);
            Assert.DoesNotContain("topsecret", result.Message);
        }
        var missing = await Client(new FakeHandler()).TestAsync(Config() with { Secrets = new Dictionary<string, string>() }, CancellationToken.None);
        Assert.Contains("clientId", missing.Message);
    }

    [Theory]
    [InlineData("21CB000SMZ", "21CB")]
    [InlineData("21cb", "21CB")]
    [InlineData("ThinkPad T14 Gen 3", null)]
    [InlineData("ThinkPad", null)]
    [InlineData(null, null)]
    public void The_machine_type_is_the_first_half_of_the_model_number(string? model, string? expected) => Assert.Equal(expected, LenovoClient.MachineType(model));

    [Fact]
    public async Task Demo_data_sends_nothing_and_stays_the_same()
    {
        var h = new FakeHandler();
        var devices = Enumerable.Range(0, 60).Select(i => new LenovoDevice($"PF{i:000000}", null)).ToList();
        var first = await Client(h).LookUpAsync(Config(demo: true), devices, CancellationToken.None);
        var second = await Client(h).LookUpAsync(Config(demo: true), devices, CancellationToken.None);
        Assert.Empty(h.Requests);
        Assert.Contains(first, a => a.Result == LenovoResult.Found);
        Assert.Equal(first.Select(a => a.Warranty?.End), second.Select(a => a.Warranty?.End));
    }
}
