using TopFeed.Core.Dns;

namespace TopFeed.Core.Tests;

public sealed class DnsNewsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
    private static DnsEntry Host(string name, string address = "10.0.0.1", bool dynamic = false) => new(name, DnsType.A, address, dynamic);

    [Fact]
    public void Only_a_static_name_that_was_not_there_is_new_and_it_keeps_its_date()
    {
        DnsEntry[] first = [Host("a"), Host("b"), Host("own", dynamic: true)];
        // Another address, a second entry and a name a device registered: no news.
        Assert.Null(DnsNews.After(null, first, [Host("a", "10.0.0.9"), Host("a", "10.0.0.10"), Host("b"), Host("own", dynamic: true), Host("laptop", dynamic: true)], true, Now));
        DnsEntry[] second = [.. first, Host("c"), new("alias", DnsType.CNAME, "a")];
        var news = DnsNews.After(null, first, second, true, Now)!;
        Assert.Equal(["alias", "c"], news.Since.Keys.Order());
        Assert.All(news.Since.Values, at => Assert.Equal(Now, at));
        // The next day, with one more.
        news = DnsNews.After(news, second, [.. second, Host("d")], true, Now.AddDays(1))!;
        Assert.Equal((Now, Now.AddDays(1)), (news.Since["c"], news.Since["d"]));
        // Gone is gone, and back is new again.
        news = DnsNews.After(news, [.. second, Host("d")], first, true, Now.AddDays(2));
        Assert.Null(news);
        Assert.Equal(Now.AddDays(3), DnsNews.After(news, first, second, true, Now.AddDays(3))!.Since["c"]);
        // A name of a device that somebody now enters by hand is new.
        Assert.Equal(["own"], DnsNews.After(null, first, [Host("a"), Host("b"), Host("own")], true, Now)!.Since.Keys);
    }

    [Fact]
    public void What_an_incomplete_reading_left_out_is_no_news_when_it_is_back()
    {
        DnsEntry[] all = [Host("a"), Host("b"), Host("c")];
        var news = DnsNews.After(null, [Host("a"), Host("b")], all, true, Now);
        // Twice without b and c.
        news = DnsNews.After(news, all, [Host("a")], false, Now.AddHours(1));
        news = DnsNews.After(news, [Host("a")], [Host("a")], false, Now.AddHours(2));
        news = DnsNews.After(news, [Host("a")], [.. all, Host("d")], true, Now.AddHours(3))!;
        Assert.Equal([("c", Now), ("d", Now.AddHours(3))], news.Since.OrderBy(n => n.Key).Select(n => (n.Key, n.Value)));
        Assert.Empty(news.Unread);
    }

    [Fact]
    public void After_a_while_a_name_is_not_new_any_more()
    {
        DnsEntry[] all = [Host("a"), Host("b")];
        var news = DnsNews.After(null, [Host("a")], all, true, Now);
        Assert.NotNull(DnsNews.After(news, all, all, true, Now.AddDays(89)));
        Assert.Null(DnsNews.After(news, all, all, true, Now.AddDays(91)));
    }
}
