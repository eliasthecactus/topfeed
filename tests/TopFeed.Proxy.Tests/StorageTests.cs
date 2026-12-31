using Microsoft.Extensions.DependencyInjection;
using TopFeed.Proxy.Storage;

namespace TopFeed.Proxy.Tests;

public sealed class StorageTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("topfeed-store-").FullName;
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static StateChange To(string? value, params AuditNote[] notes) => new(value, "admin", notes);

    [Fact]
    public async Task Values_and_the_log_are_there_after_a_restart()
    {
        using (var store = new FileStateStore(_folder))
        {
            Assert.Null(store.Read("one"));
            await store.ChangeAsync("one", old => old is null ? To("first", new AuditNote("admin", "area", "one", null, "first")) : throw new InvalidOperationException());
            await store.ChangeAsync("one", old => To(old + " and second"));
            await store.ChangeAsync("one", _ => null);
            await store.ChangeAsync("two", _ => To("x"));
            await store.ChangeAsync("two", _ => To(null));
            await store.AuditAsync(new AuditNote("admin", "area", "two", "x", "gone"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.ChangeAsync("one", _ => throw new InvalidOperationException("no")));
        }
        using var again = new FileStateStore(_folder);
        Assert.Equal(("first and second", (string?)null), (again.Read("one"), await again.ReadAsync("two")));
        Assert.Equal(["gone", "first"], (await again.AuditAsync(10)).Select(l => l.Note.NewValue));
        Assert.Single(await again.AuditAsync(1));
        if (!OperatingSystem.IsWindows())
        {
            foreach (var f in new[] { "one.json", "audit.jsonl" }) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_folder, f)));
        }
    }

    [Fact]
    public async Task Changes_at_the_same_time_do_not_get_lost()
    {
        using var store = new FileStateStore(_folder);
        await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => Task.Run(() => store.ChangeAsync("n", old => To((int.Parse(old ?? "0") + 1).ToString(), new AuditNote("a", "b", "c", null, "d"))))));
        Assert.Equal("40", store.Read("n"));
        Assert.Equal(40, (await store.AuditAsync(100)).Count);
    }

    [Fact]
    public async Task What_cannot_work_is_said_clearly()
    {
        using var store = new FileStateStore(_folder);
        Assert.Contains("only one proxy", Assert.Throws<InvalidOperationException>(() => new FileStateStore(_folder)).Message);
        Assert.Throws<ArgumentException>(() => store.Read("../other"));
        Assert.Throws<ArgumentException>(() => store.Read("one\n"));
        await store.ChangeAsync("one", _ => To("x"));
        File.WriteAllText(Path.Combine(_folder, "one.json"), "{\"value");
        Assert.Contains("damaged", Assert.Throws<InvalidOperationException>(() => store.Read("one")).Message);
        // A half line at the end of the log, after a power cut.
        await store.AuditAsync(new AuditNote("admin", "area", "k", null, "kept"));
        File.AppendAllText(Path.Combine(_folder, "audit.jsonl"), "{\"at");
        Assert.Equal("kept", Assert.Single(await store.AuditAsync(10), l => l.Note.Key == "k").Note.NewValue);
    }

    [Fact]
    public async Task The_secret_and_the_credentials_are_nowhere_in_plain_text()
    {
        await using var proxy = new ProxyHost(new FakeTopFeed());
        await proxy.ConnectAsync();
        await proxy.Integrations.SaveAsync(new() { Id = "vc", Type = IntegrationType.VCenter, Name = "vCenter", Enabled = true, Settings = new() { ["url"] = "https://vc.example.ch" } }, true, new Dictionary<string, string> { ["password"] = "Very-Secret-1" }, "admin");
        Assert.Equal("Very-Secret-1", proxy.Integrations.ConfigOf(proxy.Integrations.List[0]).Secrets["password"]);
        foreach (var file in Directory.GetFiles(proxy.Data, "*.json*"))
        {
            var text = await File.ReadAllTextAsync(file);
            Assert.DoesNotContain("Very-Secret-1", text);
            Assert.DoesNotContain(proxy.Connection.Secret!, text);
        }
        var log = await proxy.Services.GetRequiredService<FileStateStore>().AuditAsync(10);
        Assert.Contains(log, l => l.Note.NewValue!.Contains("secrets changed: password"));
    }
}
