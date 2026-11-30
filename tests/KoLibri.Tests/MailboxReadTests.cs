using Xunit;

namespace KoLibri.Tests;

public sealed class MailboxReadTests
{
    // Anonymized capture of live messages.php?box=Inbox (2026-11-30).
    private const string LiveInbox = """
        <b style="color: white">Messages: Inbox, page 1 (1 messages)</b>
        <form name=messageform method=post action=messages.php>
          <tr><td valign=top><input type=checkbox name="sel207128307"></td><td class=small><b>From</b> <a href="showplayer.php?who=100001">Sender Alpha</a> (#100001)&nbsp;[<a href="sendmessage.php?toid=100001&replyid=207128307">reply</a>]&nbsp;[<a href="sendmessage.php?toid=100001&quoteid=207128307&box=Inbox">quoted</a>]<br><b>Date:</b> Monday, November 30, 2026, 01:59AM</b><!--11/30/26 01:59:22--><br><blockquote>Hello with Meat<center><table><tr><td><img src="https://images.kingdomofloathing.com/itemimages/meat.gif" height=30 width=30 alt="Meat"></td><td valign=center>You gain 3,000,000 Meat.</td></tr></table></center></blockquote></td></tr>
          <tr><td align=center valign=bottom><a href="javascript:toggleall();"><b>X</b></a></td></tr>
        </form>
        """;

    [Fact]
    public async Task Mail_get_maps_the_live_inbox_date_sender_and_meat()
    {
        var kol = new FakeKol().On("GET messages.php", LiveInbox);
        await using var client = TestClient.Create(kol);
        await using var session = await client.OpenAsync("main");

        var page = await session.Mail.GetAsync(MailFolder.Inbox);

        var mail = Assert.Single(page.Entries);
        Assert.Equal(("207128307", "Sender Alpha (#100001)", "Hello with Meat"), (mail.Id, mail.From, mail.Text));
        Assert.Equal(3_000_000L, mail.Meat);
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 1, 59, 0, TimeSpan.Zero), mail.At);
        Assert.Contains(kol.Requests, r => r.Method == "GET" && r.Path == "/messages.php?box=Inbox&begin=1");
    }

    [Fact]
    public async Task Mail_get_reads_afternoon_dates_without_a_space_before_pm()
    {
        var kol = new FakeKol().On("GET messages.php", LiveInbox.Replace("Monday, November 30, 2026, 01:59AM",
            "Saturday, November 21, 2026, 06:35PM", StringComparison.Ordinal));
        await using var client = TestClient.Create(kol);
        await using var session = await client.OpenAsync("main");

        var mail = Assert.Single((await session.Mail.GetAsync()).Entries);

        Assert.Equal(new DateTimeOffset(2026, 11, 21, 18, 35, 0, TimeSpan.Zero), mail.At);
    }

    [Fact]
    public async Task Mail_get_rejects_an_unrecognized_mailbox_page()
    {
        var kol = new FakeKol().On("GET messages.php", "<html><body>Something else entirely</body></html>");
        await using var client = TestClient.Create(kol);
        await using var session = await client.OpenAsync("main");

        await Assert.ThrowsAsync<KolibriException>(() => session.Mail.GetAsync(MailFolder.Inbox));
        await Assert.ThrowsAsync<KolibriException>(() => session.Mail.GetAsync(MailFolder.Saved));
    }

    [Fact]
    public async Task Mail_get_returns_an_empty_folder_for_the_empty_notice()
    {
        var kol = new FakeKol().On("GET messages.php", "<p>There are no messages in this mailbox.</p>");
        await using var client = TestClient.Create(kol);
        await using var session = await client.OpenAsync("main");

        Assert.Empty((await session.Mail.GetAsync(MailFolder.Saved)).Entries);
    }
}
