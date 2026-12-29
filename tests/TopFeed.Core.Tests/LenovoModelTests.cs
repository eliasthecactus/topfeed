using TopFeed.Core.Matching;
using TopFeed.Core.Merging;
using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using static TopFeed.Core.Tests.T;

namespace TopFeed.Core.Tests;

public sealed class LenovoModelTests
{
    private const string Name = "ThinkPad P15v Gen 3", Number = "21D8006XMZ";
    private static readonly ModelNameBook Learned = new(new Dictionary<string, string> { ["21D8"] = Name }, []);
    private static readonly ModelNameBook Typed = new(new Dictionary<string, string> { ["21D8"] = Name }, new Dictionary<string, string> { ["21d8"] = " P15v G3 " });

    [Theory]
    [InlineData("21CB000SMZ", "21CB")]
    [InlineData(" 21cb ", "21CB")]
    [InlineData("2349G6G", "2349")]
    [InlineData("ThinkPad T14 Gen 3", null)]
    [InlineData("ThinkPad", null)]
    [InlineData("SM-X306B", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void The_machine_type_is_the_beginning_of_the_model_number(string? model, string? expected) => Assert.Equal(expected, LenovoModels.MachineType(model));

    [Fact]
    public void Only_a_model_of_Lenovo_is_a_number()
    {
        Assert.Equal(Number, LenovoModels.Number("Lenovo", "21d8006xmz"));
        Assert.Null(LenovoModels.Number("Dell Inc.", "7440"));
        Assert.Null(LenovoModels.Number(null, Number));
    }

    private static Dictionary<string, string> Learn(Dictionary<string, string>? known, params (string, SourceKind, string)[] reports) =>
        LenovoModels.Learn(reports, new MergePolicy().For(FieldKeys.Model).Rank, known ?? []);

    [Fact]
    public void A_name_is_learned_from_a_computer_reported_with_both()
    {
        var names = Learn(null,
            ("PF1", SourceKind.Intune, Number), ("PF1", SourceKind.PushAgent, Name), ("PF1", SourceKind.Splashtop, "P15v"),
            // Only the number, only the name, and a placeholder instead of the name.
            ("PF2", SourceKind.Intune, "21HD0043MZ"), ("PF3", SourceKind.PushAgent, "ThinkPad T14 Gen 4"),
            ("PF4", SourceKind.Intune, "11T3000AMZ"), ("PF4", SourceKind.PushAgent, "Lenovo Product"),
            // Two machine types for one serial number.
            ("PF5", SourceKind.Intune, "20XW004AMZ"), ("PF5", SourceKind.CrowdStrike, "20WM0000MZ"), ("PF5", SourceKind.PushAgent, "ThinkPad X1 Carbon Gen 9"));
        Assert.Equal(new Dictionary<string, string> { ["21D8"] = Name }, names);
    }

    [Fact]
    public void The_name_most_computers_have_counts_and_a_learned_one_stays()
    {
        (string, SourceKind, string)[] Pair(string serial, string name) => [(serial, SourceKind.Intune, Number), (serial, SourceKind.PushAgent, name)];
        Assert.Equal(Name, Learn(null, [.. Pair("A", "Wrong name"), .. Pair("B", Name), .. Pair("C", Name)])["21D8"]);
        var known = new Dictionary<string, string> { ["21D8"] = Name };
        Assert.Equal(Name, Learn(known)["21D8"]);                                             // nobody reports it any more
        Assert.Equal(Name, Learn(known, [.. Pair("A", "Another name"), .. Pair("B", Name)])["21D8"]); // as many of both
        Assert.Equal("Another name", Learn(known, Pair("A", "Another name"))["21D8"]);
    }

    private static MergedDevice Merge(ModelNameBook names, IReadOnlyDictionary<string, MergedField>? previous, params SourceRecord[] records) =>
        new FieldMerger(new MergePolicy { ModelNames = names }).Merge(records.Select(r => new LinkedRecord(r)).ToList(), Now, previous: previous);

    private static SourceRecord Lenovo(SourceKind source, string model, int daysAgo = 0, string serial = "PF1") =>
        Rec(source, source.ToString(), b => b.Serial(serial, "LENOVO").F(FieldKeys.Serial, serial).F(FieldKeys.Manufacturer, "LENOVO").F(FieldKeys.Model, model).Seen(Now.AddDays(-daysAgo)));

    private static (string?, string?) Of(MergedDevice m) => (m.Get(FieldKeys.Model), m.Get(FieldKeys.ModelNumber));

    [Fact]
    public void The_model_gets_the_name_and_the_number_a_field_of_its_own()
    {
        var m = Merge(Learned, null, Lenovo(SourceKind.Intune, "21d8006xmz"));
        Assert.Equal((Name, Number), Of(m));
        Assert.Equal("priority, name of machine type 21D8", m.Fields[FieldKeys.Model].Reason);
        Assert.Equal(SourceKind.Intune, m.Fields[FieldKeys.Model].Source);
        // The number of the configuration, not just the machine type another source has.
        Assert.Equal((Name, Number), Of(Merge(Learned, null, Lenovo(SourceKind.Intune, "21D8"), Lenovo(SourceKind.CrowdStrike, Number))));
        // No name yet: the number is the model, as before.
        Assert.Equal((Number, Number), Of(Merge(ModelNameBook.Empty, null, Lenovo(SourceKind.Intune, Number))));
        // The name an agent reports needs no book, and another manufacturer has no such number.
        Assert.Equal((Name, Number), Of(Merge(ModelNameBook.Empty, null, Lenovo(SourceKind.PushAgent, Name), Lenovo(SourceKind.Intune, Number))));
        Assert.Equal(("7440", null), Of(Merge(Learned, null, Rec(SourceKind.Intune, "i", b => b.F(FieldKeys.Manufacturer, "Dell Inc.").F(FieldKeys.Model, "7440")))));
    }

    [Fact]
    public void A_typed_name_counts_for_every_device_of_the_machine_type()
    {
        Assert.Equal(("P15v G3", Number), Of(Merge(Typed, null, Lenovo(SourceKind.Intune, Number))));
        var m = Merge(Typed, null, Lenovo(SourceKind.PushAgent, Name), Lenovo(SourceKind.Intune, Number));
        Assert.Equal(("P15v G3", Number), Of(m));
        Assert.Equal("priority, typed name of machine type 21D8", m.Fields[FieldKeys.Model].Reason);
        // The learned name does not replace what a source says.
        Assert.Equal(("ThinkPad P15v", Number), Of(Merge(Learned, null, Lenovo(SourceKind.PushAgent, "ThinkPad P15v"), Lenovo(SourceKind.Intune, Number))));
    }

    [Fact]
    public void An_old_number_is_not_the_one_of_the_computer_and_a_known_one_stays()
    {
        // Intune last saw the computer that had the name before.
        Assert.Equal(("ThinkPad T14 Gen 4", null), Of(Merge(Typed, null, Lenovo(SourceKind.PushAgent, "ThinkPad T14 Gen 4"), Lenovo(SourceKind.Intune, Number, daysAgo: 60))));

        var before = Merge(Learned, null, Lenovo(SourceKind.PushAgent, Name), Lenovo(SourceKind.Intune, Number)).Fields;
        Assert.Equal((Name, Number), Of(Merge(Learned, before, Lenovo(SourceKind.PushAgent, Name))));
        Assert.Equal((Name, null), Of(Merge(Learned, before, Lenovo(SourceKind.PushAgent, Name, serial: "PF2"))));
        Assert.Equal(("ThinkPad T14 Gen 4", null), Of(Merge(Learned, before, Lenovo(SourceKind.PushAgent, "ThinkPad T14 Gen 4"))));
    }

    private static IReadOnlyList<Evidence> Compare(ModelNameBook names, string recordModel, string deviceModel, string? deviceNumber = null)
    {
        var settings = new MatchSettings { ModelNames = names };
        var device = Dev(Guid.NewGuid(), d => d with
        {
            Hostnames = ["nb-1"],
            Attributes = new DeviceAttributes { Manufacturer = "LENOVO", ModelFamily = names.Family("LENOVO", deviceModel), ModelNumber = LenovoModels.Number("LENOVO", deviceNumber ?? deviceModel) },
        });
        var r = new DeviceMatcher(settings).Match(Rec(SourceKind.CrowdStrike, "c", b => b.Host("nb-1").F(FieldKeys.Manufacturer, "LENOVO").F(FieldKeys.Model, recordModel)), new MatchIndex([device]), Ctx());
        return r.Candidates.Single().Evidence.Where(e => e.Attribute.StartsWith("model", StringComparison.Ordinal)).ToList();
    }

    [Fact]
    public void The_number_and_the_name_are_the_same_model_for_matching()
    {
        Assert.Equal("model", Assert.Single(Compare(Learned, Number, Name)).Attribute);
        Assert.Equal("model", Assert.Single(Compare(Typed, Name, "P15v G3", Number)).Attribute); // the source has the name the admin replaced
        Assert.Equal("model", Assert.Single(Compare(ModelNameBook.Empty, "21D8", Number)).Attribute);
        // Nobody knows the name: that is no difference.
        Assert.Empty(Compare(ModelNameBook.Empty, Number, Name));
        // Two configurations of one model are two computers, and another model is another one.
        Assert.Equal("model_mismatch", Assert.Single(Compare(Learned, "21D8005MGE", Name, Number)).Attribute);
        Assert.Equal("model_mismatch", Assert.Single(Compare(Learned, Number, "ThinkPad T14 Gen 4")).Attribute);
    }
}
