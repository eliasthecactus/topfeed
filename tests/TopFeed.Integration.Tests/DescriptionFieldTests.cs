using TopFeed.Core.Matching;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Core.Transformation;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

/// <summary>The description: Intune notes before the Active Directory description, and unread notes are not emptied ones.</summary>
[Collection("pipeline")]
public sealed class DescriptionFieldTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static SourceRecord Rec(SourceKind source, string id, string? description, params string[] unread) => new()
    {
        Source = source, RecordId = id, LastSeen = Now, Ids = new Identifiers { Hostname = "nb-descr" }, UnreadFields = unread,
        Fields = description is null ? new Dictionary<string, FieldValue>() : new Dictionary<string, FieldValue> { [FieldKeys.Description] = new(description, Now) },
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // Active Directory linked by name only
    public void Intune_notes_win_over_the_AD_description_and_AD_fills_the_gap(bool weak)
    {
        var merger = new FieldMerger(new RulesConfig().ToMergePolicy());
        MergedField? Merge(string? intune) => merger.Merge(
            [new(Rec(SourceKind.ActiveDirectory, "ad", "from AD"), IsWeakLink: weak), new(Rec(SourceKind.Intune, "in", intune))], Now).Fields.GetValueOrDefault(FieldKeys.Description);

        Assert.Equal(("from Intune", SourceKind.Intune), (Merge("from Intune")!.Value, Merge("from Intune")!.Source));
        Assert.Equal(("from AD", SourceKind.ActiveDirectory), (Merge(null)!.Value, Merge(null)!.Source));
    }

    private static MergedField? AllOf(RulesConfig rules, params LinkedRecord[] records) =>
        new FieldMerger(rules.ToMergePolicy()).Merge(records, Now).Fields.GetValueOrDefault(FieldKeys.AllDescriptions);

    [Fact]
    public void The_descriptions_of_all_sources_are_put_together_with_the_name_of_their_source()
    {
        LinkedRecord ad = new(Rec(SourceKind.ActiveDirectory, "ad", "File server"), IsWeakLink: true), intune = new(Rec(SourceKind.Intune, "in", "Room 12")), vc = new(Rec(SourceKind.VCenter, "vc", "Owner: IT"));
        var none = new LinkedRecord(Rec(SourceKind.CrowdStrike, "cs", null));

        Assert.Equal("vCenter: Owner: IT | Intune: Room 12 | Active Directory: File server", AllOf(new RulesConfig(), ad, none, intune, vc)!.Value);
        // The name is there for a single source too, and nothing without a description.
        Assert.Equal("Active Directory: File server", AllOf(new RulesConfig(), ad, none)!.Value);
        Assert.Null(AllOf(new RulesConfig(), none));
        Assert.Null(AllOf(new RulesConfig(), new LinkedRecord(Rec(SourceKind.Intune, "in", "n/a"))));
        // The order under Rules, for this field.
        var rules = new RulesConfig { FieldPriorities = new() { [FieldKeys.AllDescriptions] = [SourceKind.ActiveDirectory] } };
        Assert.Equal("Active Directory: File server | Intune: Room 12 | vCenter: Owner: IT", AllOf(rules, vc, intune, ad)!.Value);
    }

    [Fact]
    public void The_same_text_is_there_once_and_a_replaced_record_does_not_count()
    {
        var same = AllOf(new RulesConfig(), new(Rec(SourceKind.ActiveDirectory, "ad", "file server ")), new(Rec(SourceKind.VCenter, "vc", "File server")),
            new(Rec(SourceKind.Intune, "old", "Old enrolment"), IsSuperseded: true));
        Assert.Equal("vCenter, Active Directory: File server", same!.Value);
    }

    [Fact]
    public void A_source_that_has_not_seen_the_device_for_long_keeps_its_text()
    {
        var old = Rec(SourceKind.Intune, "in", "Room 12") with { LastSeen = Now.AddDays(-60) };
        var merged = new FieldMerger(new RulesConfig().ToMergePolicy()).Merge([new(old), new(Rec(SourceKind.ActiveDirectory, "ad", "File server"))], Now);
        // The single description falls back to the source that is current, the text of all sources stays the same.
        Assert.Equal("File server", merged.Get(FieldKeys.Description));
        Assert.Equal("Intune: Room 12 | Active Directory: File server", merged.Get(FieldKeys.AllDescriptions));
    }

    [Fact]
    public async Task The_descriptions_of_all_sources_reach_the_mapped_field_and_settle()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var mapping = await settings.MappingAsync();
        await settings.SetAsync(SettingKeys.TopdeskMapping, mapping with
        {
            HardwareTemplates = mapping.HardwareTemplates.Select(t => t with { Fields = [.. t.Fields, new(FieldKeys.AllDescriptions, "descriptions")] }).ToList(),
        }, "test");
        await p.RunAsync();

        var device = await p.QueryAsync(async db => (await db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null).ToListAsync())
            .First(d => Json.Read<Dictionary<string, MergedField>>(d.MergedJson).GetValueOrDefault(FieldKeys.AllDescriptions)?.Value is { } v && v.Contains("vCenter: ") && v.Contains(" | Active Directory: ")));
        var written = (await p.Topdesk.GetAssetAsync(device.TopdeskAssetId, default))!.Fields.GetValueOrDefault("descriptions");
        Assert.Matches("^vCenter: Maintenance window .+ \\| Active Directory: Application server [0-9]+$", written);

        // The next run finds the same text and writes nothing.
        var before = p.Topdesk.Writes.Count;
        await p.QueryAsync(db => db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true)));
        await p.RunAsync();
        Assert.DoesNotContain(p.Topdesk.Writes.Skip(before), w => w.Payload.ContainsKey("descriptions"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // a value rule changes the value: the original is what is kept
    public async Task Unread_notes_keep_the_stored_value_and_emptied_notes_do_not(bool withRule)
    {
        await using var p = await Pipeline.CreateAsync();
        if (withRule)
            await p.Services.GetRequiredService<SettingsStore>().SetAsync(SettingKeys.Fields, new FieldsConfig
            {
                ValueRules = [new ValueRule { Name = "Shorten", Source = SourceKind.Intune, Field = FieldKeys.Description, Steps = [new ValueStep { Kind = ValueStepKind.Extract, Pattern = "^Room (.+)$" }] }],
            }, "test");
        var expected = withRule ? "12" : "Room 12";

        async Task<string?> StoreAsync(SourceRecord r)
        {
            await p.QueryAsync(async db => await RecordStore.UpsertAsync(db, "intune-x", [r], true, true, new MatchSettings(), Now, default));
            var json = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(x => x.IntegrationId == "intune-x").Select(x => x.NormalizedJson).SingleAsync());
            Assert.DoesNotContain("unreadFields", json, StringComparison.OrdinalIgnoreCase);
            return Json.Read<SourceRecord>(json).Field(FieldKeys.Description);
        }

        Assert.Null(await StoreAsync(Rec(SourceKind.Intune, "d1", null, FieldKeys.Description))); // nothing stored yet
        Assert.Equal(expected, await StoreAsync(Rec(SourceKind.Intune, "d1", "Room 12")));
        Assert.Equal(expected, await StoreAsync(Rec(SourceKind.Intune, "d1", null, FieldKeys.Description)));
        Assert.Equal(expected, await StoreAsync(Rec(SourceKind.Intune, "d1", null, FieldKeys.Description)));
        Assert.Null(await StoreAsync(Rec(SourceKind.Intune, "d1", null)));
    }
}
