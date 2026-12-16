using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Integration.Tests;

[Collection("pipeline")]
public sealed class SyncProgressTests
{
    private static readonly string[] Plan = [SyncProgress.TopdeskStep, "source:a", "source:b", SyncProgress.DevicesStep];

    [Fact]
    public void The_share_follows_the_times_of_the_last_run_and_the_count_of_the_step()
    {
        var p = new SyncProgress();
        var t = DateTimeOffset.UtcNow;
        Assert.Null(p.Current(t));
        p.Start("manual", t, new Dictionary<string, double> { ["topdesk"] = 10, ["source:a"] = 20, ["source:b"] = 100, ["devices"] = 70 }, Plan);
        Assert.Equal(0, p.Current(t)!.Fraction);
        p.Step(SyncProgress.TopdeskStep, "Reading");
        p.OnlySources(["a"]);   // b is not due: 100 seconds in all

        p.Step("source:a", "Reading A");
        Assert.Equal(.1, p.Current(DateTimeOffset.UtcNow)!.Fraction, 1);
        Assert.Equal(.2, p.Current(DateTimeOffset.UtcNow.AddSeconds(10))!.Fraction, 1);
        // Longer than last time: it waits near the end of the step, and never goes back.
        var waiting = p.Current(DateTimeOffset.UtcNow.AddHours(1))!.Fraction;
        Assert.InRange(waiting, .2, .3);
        Assert.Equal(waiting, p.Current(DateTimeOffset.UtcNow)!.Fraction);

        p.Step(SyncProgress.DevicesStep, "Updating devices");
        p.Expect(4);
        p.Advance();
        p.Advance();
        var s = p.Current(DateTimeOffset.UtcNow)!;
        Assert.Equal(("Updating devices", 2, (int?)4), (s.Step, s.Done, s.Total));
        Assert.InRange(s.Fraction, .4, .8);
        p.Advance();
        p.Advance();
        Assert.Equal(.99, p.Current(DateTimeOffset.UtcNow)!.Fraction);   // full only when the sync is over

        var seconds = p.Complete();
        Assert.Equal(100, seconds["source:b"]);   // not read this time: its old time stays
        Assert.True(seconds["source:a"] < 20);
        p.Stop();
        Assert.Null(p.Current(DateTimeOffset.UtcNow));
    }

    [Fact]
    public void More_items_than_last_time_are_shown_without_a_total()
    {
        var p = new SyncProgress();
        p.Start("manual", DateTimeOffset.UtcNow, null, Plan);
        p.Step(SyncProgress.TopdeskStep, "Reading");
        p.Expect(1, approximate: true);
        p.Advance();
        Assert.Equal(1, p.Current(DateTimeOffset.UtcNow)!.Total);
        p.Advance();
        Assert.Null(p.Current(DateTimeOffset.UtcNow)!.Total);
        Assert.Equal(2, p.Current(DateTimeOffset.UtcNow)!.Done);
    }

    [Fact]
    public async Task A_sync_says_what_it_does_and_keeps_the_times_of_its_steps()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var progress = p.Orchestrator.Progress;
        Assert.Null(progress.Current(DateTimeOffset.UtcNow));
        var seen = new List<SyncProgressState>();
        using var stop = new CancellationTokenSource();
        var watch = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                if (progress.Current(DateTimeOffset.UtcNow) is { } s && (seen.Count == 0 || seen[^1] != s)) seen.Add(s);
                await Task.Delay(1);
            }
        });
        await p.RunAsync();
        await stop.CancelAsync();
        await watch;
        Assert.Null(progress.Current(DateTimeOffset.UtcNow));
        Assert.Contains(seen, s => s.Step.Contains("(source 1 of "));
        Assert.Contains(seen, s => s is { Step: "Updating devices", Total: > 0, Done: > 0 } && s.Done <= s.Total);
        Assert.Contains(seen, s => s is { Step: "Updating software", Total: > 0, Done: > 0 } && s.Done <= s.Total);
        Assert.Equal(seen.Select(s => s.Fraction).Order(), seen.Select(s => s.Fraction));

        var stored = await p.QueryAsync(db => db.Settings.Where(s => s.Key == "sync_step_seconds").Select(s => s.ValueJson).SingleAsync());
        Assert.Contains("\"devices\"", stored);
        Assert.Contains("\"source:", stored);
    }
}
