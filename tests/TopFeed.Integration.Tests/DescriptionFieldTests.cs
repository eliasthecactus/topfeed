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
