using System.Text.Json;
using TopFeed.Core.Alerts;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

/// <summary>The warnings and errors an agent logged reach TopFeed with its report (agent 1.8 and later).</summary>
public sealed class AgentNotesTests
{
    private static readonly JsonSerializerOptions AgentJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private static string NewSecret() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    [Fact]
    public void Notes_as_the_agents_send_them_are_cut_and_odd_ones_never_cost_the_inventory()
    {
        var many = string.Join(",", Enumerable.Range(1, 25).Select(i => $$"""{"level":"warn","message":"Warning {{i}}","last_at":"2026-12-21T10:{{i:00}}:00Z","count":1}"""));
        var payload = JsonSerializer.Deserialize<PushPayload>($$"""
            {"agent_id":"{{Guid.NewGuid()}}","hostname":"PC-NOTES","collected_at":"2026-12-21T12:00:00Z",
             "agent_notes":[null,{"level":"ERROR","message":"The update did not complete","first_at":"2026-12-21T09:00:00Z","last_at":"2026-12-21T09:30:00Z","count":3},
               {"level":"odd","message":"{{new string('x', 600)}}"},{"level":"warn","message":"  "},{{many}}]}
            """, AgentJson)!;
        Assert.Empty(PushIngest.Validate(payload));

        var notes = AgentNotes.Clean(payload.AgentNotes)!;
        Assert.Equal(AgentNotes.MaxNotes, notes.Count);
        var error = notes[0];
        Assert.True(error.IsError);
        Assert.Equal("The update did not complete", error.Message);
        Assert.Equal(3, error.Count);
        Assert.Equal(new DateTimeOffset(2026, 12, 21, 9, 30, 0, TimeSpan.Zero), error.LastAt);
        // An unknown level counts as a warning, a long message is cut, an empty one is left out; the newest come first.
        Assert.Equal("Warning 25", notes[1].Message);
        Assert.All(notes.Skip(1), n => Assert.Equal(AgentNotes.Warn, n.Level));
        Assert.All(notes, n => Assert.True(n.Message.Length <= AgentNotes.MaxMessageLength));
        // Agents before 1.8 send none: not the same as none logged.
        Assert.Null(AgentNotes.Clean(null));
        Assert.Empty(AgentNotes.Clean([])!);
    }

    [Fact]
    public void Notes_agent_1_8_0_sent_as_text_are_read_back_and_broken_ones_are_left_out()
    {
        // Windows agent 1.8.0 wrote each note as PowerShell's text of it; the inventory was refused because of that.
        var payload = JsonSerializer.Deserialize<PushPayload>($$"""
            {"agent_id":"{{Guid.NewGuid()}}","hostname":"PC-NOTES","collected_at":"2026-12-21T12:00:00Z",
             "agent_notes":["@{level=error; message=Download failed; retry later; first_at=2026-12-21T09:00:00Z; last_at=2026-12-21T09:30:00Z; count=4}",
               "just text",42,{"level":"warn","message":"Bad count","count":"many"},{"level":"warn","message":"Fine","count":2}]}
            """, AgentJson)!;
        Assert.Empty(PushIngest.Validate(payload));

        var notes = AgentNotes.Clean(payload.AgentNotes)!;
        Assert.Equal(2, notes.Count);
        Assert.True(notes[0].IsError);
        Assert.Equal("Download failed; retry later", notes[0].Message);
        Assert.Equal(4, notes[0].Count);
        Assert.Equal(new DateTimeOffset(2026, 12, 21, 9, 30, 0, TimeSpan.Zero), notes[0].LastAt);
        Assert.Equal("Fine", notes[1].Message);

        // Something that is no list at all costs nothing either.
        var odd = JsonSerializer.Deserialize<PushPayload>($$"""{"agent_id":"{{Guid.NewGuid()}}","agent_notes":"oops"}""", AgentJson)!;
        Assert.Empty(AgentNotes.Clean(odd.AgentNotes)!);
    }

    [Fact]
    public async Task An_error_in_the_last_report_raises_an_alert_until_a_report_brings_none()
    {
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        var agentId = Guid.NewGuid();
        Assert.Equal("approved", (await svc.EnrollAsync(new EnrollRequest(agentId, NewSecret(), "PC-AGENT-ERR", "SER-AGENT-ERR", null, null, null, null, "1.8.0"), "enrollment key test", "10.0.0.7")).Status);
        var id = await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.AgentId == agentId.ToString()).Select(e => e.Id).SingleAsync());
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var (rules, notifications, mapping) = (await settings.RulesAsync(), await settings.NotificationsAsync(), await settings.MappingAsync());
        Task Evaluate() => p.QueryAsync(db => AlertService.EvaluateAsync(db, rules, notifications, mapping, DateTimeOffset.UtcNow, default));
        Task<AlertEntity?> Alert() => p.QueryAsync(db => db.Alerts.AsNoTracking().SingleOrDefaultAsync(a => a.Type == nameof(AlertType.AgentErrors)));

        // Warnings alone show on the device page, they raise no alert.
        await svc.ReportedAsync(id, "1.8.0", notes: [new AgentNote(AgentNotes.Warn, "The server certificate is not verified (-Insecure).", null, DateTimeOffset.UtcNow, 12)]);
        await Evaluate();
        Assert.Null(await Alert());
        Assert.Contains("not verified", await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.Id == id).Select(e => e.NotesJson).SingleAsync()));

        await svc.ReportedAsync(id, "1.8.0", notes:
        [
            new AgentNote(AgentNotes.Error, "Downloading the agent from https://topfeed.example.ch failed.", null, DateTimeOffset.UtcNow, 2),
            new AgentNote(AgentNotes.Warn, "Extension backup.ps1 ended with exit code 1", null, DateTimeOffset.UtcNow, 1),
        ]);
        await Evaluate();
        var alert = await Alert();
        Assert.NotNull(alert);
        Assert.Equal("open", alert.Status);
        Assert.Equal("PC-AGENT-ERR: the push agent reports an error", alert.Title);
        Assert.Contains("Downloading the agent", alert.Details);
        Assert.Contains("2 times", alert.Details);
        Assert.DoesNotContain("backup.ps1", alert.Details);

        // The next report brings none: resolved. An agent before 1.8 sends none at all: nothing to show, no alert.
        await svc.ReportedAsync(id, "1.8.0", notes: []);
        await Evaluate();
        Assert.Equal("resolved", (await Alert())!.Status);
        await svc.ReportedAsync(id, "1.7.0");
        Assert.Null(await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.Id == id).Select(e => e.NotesJson).SingleAsync()));
    }
}
