using Xunit;
using KoLibri.Core.Basis;
using KoLibri.Core.Spiel;

namespace KoLibri.Core.Tests;

public sealed class KoLMailboxTests
{
    [Fact]
    public void Inbox_parser_reads_sender_date_and_text_and_keeps_message_boundaries()
    {
        var inbox = KoLMailbox.ParseInbox("""
            <table>
            <tr><td valign=top><input type=checkbox name="101"></td><td>
            <b>From:</b> <a href="showplayer.php?who=5">Player &amp; Co</a> [<a href="reply.php">reply</a>]<br>
            <b>Date:</b> Friday 10:00<br>First line<br>Second line
            </td></tr>
            <tr><td valign="top"><input name="102" type="checkbox"></td><td>
            <b>From:</b> System<br><b>Date:</b> Saturday 10:00<br>System notice
            </td></tr><tr><td><b>X</b></td></tr></table>
            """);

        Assert.True(inbox.Recognized);
        Assert.Collection(inbox.Entries,
            first =>
            {
                Assert.Equal("101", first.Id);
                Assert.Equal("Player & Co", first.Sender);
                Assert.Equal("Friday 10:00", first.Date);
                Assert.Equal("First line\nSecond line", first.Text);
            },
            second => Assert.Equal(new KoLMailEntry("102", "System", "Saturday 10:00", "System notice"), second));
    }

    [Fact]
    public void Inbox_separates_the_meat_attachment_and_leaves_plain_text_in_the_message()
    {
        var inbox = KoLMailbox.ParseInbox("""
            <td valign=top><input name="101"><b>From:</b> Player<br>
            <b>Date:</b> Friday<br>You gain 9 Meat (quoted).<br>
            <img src="/images/itemimages/meat.gif" height=30 width=30 alt="Meat">You gain 1,234 Meat
            </td><b>X</b>
            """);

        var message = Assert.Single(inbox.Entries);
        Assert.Equal(1234L, message.AttachedMeat);
        Assert.True(message.HasAttachedMeat);
        Assert.Equal("You gain 9 Meat (quoted).", message.Text);
    }

    [Fact]
    public void Inbox_parses_single_and_multi_item_tables_alongside_meat_and_strips_attachment_markup()
    {
        var inbox = KoLMailbox.ParseInbox("""
            <td valign=top><input name="201"><b>From:</b> koschka<br>
            <b>Date:</b> Sunday 12:00<br>Here is the loot!<br>
            <center><table class="item" style="float: none" rel="id=10881&s=0&q=0&d=1&g=0&t=1&n=1&m=0&p=0&u=."><tr><td><img src="https://d2uyhvukfffg5a.cloudfront.net/itemimages/11clover.gif" alt="11-leaf clover" title="11-leaf clover" class=hand onClick='descitem(856495232)'></td><td valign=center class=effect>You acquire an item: <b>11-leaf clover</b></td></tr></table></center>
            <center><table class="item" style="float: none" rel="id=11341&s=0&q=0&d=1&g=0&t=1&n=2&m=0&p=0&u=."><tr><td><img src="https://d2uyhvukfffg5a.cloudfront.net/itemimages/leaf.gif" alt="inflammable leaf" title="inflammable leaf" class=hand onClick='descitem(169088498)'></td><td valign=center class=effect>You acquire <b>2 inflammable leaves</b></td></tr></table></center>
            <center><table><tr><td><img src="/images/itemimages/meat.gif" height=30 width=30 alt="Meat"></td><td valign=center>You gain 50,000 Meat.</td></tr></table></center>
            </td><b>X</b>
            """);

        var message = Assert.Single(inbox.Entries);
        Assert.Equal("Here is the loot!", message.Text);
        Assert.Equal(50_000L, message.AttachedMeat);
        Assert.Collection(message.AttachedItems,
            first => Assert.Equal(new KoLMailParsedItem(10881, "856495232", "11-leaf clover", 1), first),
            second => Assert.Equal(new KoLMailParsedItem(11341, "169088498", "inflammable leaf", 2), second));
    }

    [Fact]
    public void Inbox_parses_descitem_only_fallback_and_ignores_spoofed_plain_text()
    {
        var inbox = KoLMailbox.ParseInbox("""
            <td valign=top><input name="202"><b>From:</b> Trickster<br>
            <b>Date:</b> Sunday 12:05<br>You acquire an item: Mr. Accessory<br>You acquire 999 tiny plastic skeletons<br>
            <img src="/images/itemimages/11clover.gif" alt="11-leaf clover" onClick="descitem(856495232)"> You acquire an item: <b>11-leaf clover</b>
            </td><b>X</b>
            """);

        var message = Assert.Single(inbox.Entries);
        Assert.Equal("You acquire an item: Mr. Accessory\nYou acquire 999 tiny plastic skeletons", message.Text);
        var item = Assert.Single(message.AttachedItems);
        Assert.Equal(new KoLMailParsedItem(null, "856495232", "11-leaf clover", 1), item);
    }

    [Fact]
    public void Inbox_handles_item_named_X_entity_escaped_rel_s3_meat_and_split_bold_quantity()
    {
        var inbox = KoLMailbox.ParseInbox("""
            <table>
            <tr><td valign=top><input name="301"><b>From:</b> Sender<br>
            <b>Date:</b> Monday 09:00<br>There are no messages in this mailbox. (quoted)<br>
            <center><table class="item" rel="id=9543&amp;n=1"><tr><td><img src="/images/itemimages/x.gif" alt="X" onClick='descitem(111111)'></td><td>You acquire an item: <b>X</b></td></tr></table></center>
            <center><table class="item" rel="s=0&amp;id=10881&amp;n=2"><tr><td><img src="/images/itemimages/11clover.gif" alt="11-leaf clover" onClick='descitem(856495232)'></td><td>You acquire <b>2 11-leaf clovers</b></td></tr></table></center>
            <img src="/images/itemimages/tooth.gif" onClick="descitem(222222)"> You acquire <b>2</b> <b>seal teeth</b>
            <img src="https://s3.amazonaws.com/images.kingdomofloathing.com/itemimages/meat.gif" height=30 width=30 alt="Meat">You gain 7,500 Meat.
            </td></tr><tr><td><b>X</b></td></tr></table>
            """);

        Assert.True(inbox.Recognized);
        var message = Assert.Single(inbox.Entries);
        Assert.Equal("There are no messages in this mailbox. (quoted)", message.Text);
        Assert.Equal(7_500L, message.AttachedMeat);
        Assert.True(message.HasAttachedItems);
        Assert.Equal("X, 2x 11-leaf clover, 2x seal teeth", message.AttachedItemsLabel);
        Assert.Collection(message.AttachedItems,
            first => Assert.Equal(new KoLMailParsedItem(9543, "111111", "X", 1), first),
            second => Assert.Equal(new KoLMailParsedItem(10881, "856495232", "11-leaf clover", 2), second),
            third => Assert.Equal(new KoLMailParsedItem(null, "222222", "seal teeth", 2), third));
    }

    [Fact]
    public void Inbox_ignores_metadata_only_item_tables_without_acquisition_text_and_handles_truncated_html()
    {
        var repeatedUnclosed = string.Concat(Enumerable.Repeat("""<table class="item" rel="id=10881"><tr><td>truncated""", 100));
        var inbox = KoLMailbox.ParseInbox($"""
            <td valign=top><input name="302"><b>From:</b> Info<br>
            <b>Date:</b> Monday 09:10<br>Catalog note:
            <table class="item" rel="id=10881"><tr><td><img src="/images/itemimages/11clover.gif" alt="11-leaf clover" onClick='descitem(856495232)'></td><td>11-leaf clover (info only)</td></tr></table>
            {repeatedUnclosed}
            </td><b>X</b>
            """);

        var message = Assert.Single(inbox.Entries);
        Assert.Empty(message.AttachedItems);
        Assert.False(message.HasAttachedItems);
        Assert.Contains("11-leaf clover (info only)", message.Text);
    }

    [Theory]
    [InlineData("Messages: Inbox, page 1 (1 - 10 of 12)", 1, true)]
    [InlineData("Messages: Inbox, page 2 (11 - 12 of 12)", 2, false)]
    [InlineData("Messages: Inbox, page 1 (1 message)", 1, false)]
    public void Inbox_parser_reads_pagination(string heading, int page, bool hasNext)
    {
        var inbox = KoLMailbox.ParseInbox($"""
            <b>{heading}</b>
            <td valign=top><input name="101"><b>From:</b> Player<br>
            <b>Date:</b> Friday<br>Hello</td>
            """);

        Assert.True(inbox.Recognized);
        Assert.Equal(page, inbox.Page);
        Assert.Equal(hasNext, inbox.HasNextPage);
    }

    [Fact]
    public void Empty_mailbox_and_unrecognized_page_are_distinct()
    {
        var empty = KoLMailbox.ParseInbox("<p>There are no messages in this mailbox.</p>");
        Assert.True(empty.Recognized);
        Assert.Empty(empty.Entries);
        Assert.False(KoLMailbox.ParseInbox("<p>Unexpected page</p>").Recognized);
    }

    // Anonymized capture of live messages.php?box=Inbox (2026-11-30).
    internal const string LiveInbox = """
        <b style="color: white">Messages: Inbox, page 1 (2 messages)</b>
        <form name=messageform method=post action=messages.php>
          <input type=hidden name=the_action value="">
          <input type=hidden name=pwd value="REDACTED">
          <input type=hidden name=box value="Inbox">
          <tr><td align=center valign=bottom><a href="javascript:toggleall();"><b>X</b></a></td><td><table width=100%><tr><td class=small>&nbsp;</td><td align=right class=small>With checked: <a href='javascript:with(document.messageform) { the_action.value="save"; submit(); }'>[save]</a> <a href='javascript:with(document.messageform) { the_action.value="delete"; submit(); }'>[delete]</a></td></tr></table></td></tr>
          <tr><td valign=top><input type=checkbox name="sel207128307"></td><td class=small><b>From</b> <a href="showplayer.php?who=100001">Sender Alpha</a> (#100001)&nbsp;[<a href="sendmessage.php?toid=100001&replyid=207128307">reply</a>]&nbsp;[<a href="sendmessage.php?toid=100001&quoteid=207128307&box=Inbox">quoted</a>]<br><b>Date:</b> Monday, November 30, 2026, 01:59AM</b><!--11/30/26 01:59:22--><br><blockquote>Hello with Meat<center><table><tr><td><img src="https://images.kingdomofloathing.com/itemimages/meat.gif" height=30 width=30 alt="Meat"></td><td valign=center>You gain 3,000,000 Meat.</td></tr></table></center></blockquote></td></tr>
          <tr><td valign=top><input type=checkbox name="sel206901109"></td><td class=small><b>From</b> <a href="showplayer.php?who=100001">Sender Alpha</a> (#100001)&nbsp;[<a href="sendmessage.php?toid=100001&replyid=206901109">reply</a>]&nbsp;[<a href="sendmessage.php?toid=100001&quoteid=206901109&box=Inbox">quoted</a>]<br><b>Date:</b> Saturday, November 21, 2026, 06:35PM</b><!--11/21/26 18:35:59--><br><blockquote>Sent with KoLibri.<center><table class="item" style="float: none" rel="id=8763&s=0&q=0&d=0&g=0&t=1&n=1&m=0&p=0&u=u&ou=SPEND"><tr><td><img src="https://images.kingdomofloathing.com/itemimages/jarl_bacon.gif" alt="BACON" title="BACON" class=hand onClick='descitem(570568990)' ></td><td valign=center class=effect>You acquire an item: <b>BACON</b></td></tr></table></center></blockquote></td></tr>
          <tr><td align=center valign=bottom><a href="javascript:toggleall();"><b>X</b></a></td><td><table width=100%><tr><td class=small>&nbsp;</td><td align=right class=small>With checked: <a href='javascript:with(document.messageform) { the_action.value="save"; submit(); }'>[save]</a> <a href='javascript:with(document.messageform) { the_action.value="delete"; submit(); }'>[delete]</a></td></tr></table></td></tr>
        </form>
        """;

    [Fact]
    public void Live_inbox_reads_sel_checkboxes_reply_and_quoted_links_and_the_meat_table()
    {
        var inbox = KoLMailbox.ParseInbox(LiveInbox);

        Assert.True(inbox.Recognized);
        Assert.Equal(1, inbox.Page);
        Assert.False(inbox.HasNextPage);
        Assert.Collection(inbox.Entries,
            meat =>
            {
                Assert.Equal("207128307", meat.Id);
                Assert.Equal("Sender Alpha (#100001)", meat.Sender);
                Assert.Null(meat.Recipient);
                Assert.Equal("Monday, November 30, 2026, 01:59AM", meat.Date);
                Assert.Equal("Hello with Meat", meat.Text);
                Assert.Equal(3_000_000L, meat.AttachedMeat);
            },
            item =>
            {
                Assert.Equal("206901109", item.Id);
                Assert.Equal("Sender Alpha (#100001)", item.Sender);
                Assert.Equal("Saturday, November 21, 2026, 06:35PM", item.Date);
                Assert.Equal("Sent with KoLibri.", item.Text);
                Assert.Equal(0L, item.AttachedMeat);
                Assert.Equal(new KoLMailParsedItem(8763, "570568990", "BACON", 1), Assert.Single(item.AttachedItems));
            });
    }

    [Fact]
    public void Live_outbox_reads_the_recipient()
    {
        var outbox = KoLMailbox.ParseFolder("""
            <b style="color: white">Messages: Outbox, page 1 (2 messages)</b>
            <tr><td valign=top><input type=checkbox name="sel78734260"></td><td class=small><b>To</b> <a href="showplayer.php?who=100002">Recipient Beta</a> (#100002)&nbsp;[<a href="sendmessage.php?toid=100002&replyid=78734260">reply</a>]&nbsp;<br><b>Date:</b> Sunday, November 29, 2026, 07:59PM</b><!--11/29/26 19:59:22--><br><blockquote>Hello with Meat<center><table><tr><td><img src="https://images.kingdomofloathing.com/itemimages/meat.gif" height=30 width=30 alt="Meat"></td><td valign=center>You gain 3,000,000 Meat.</td></tr></table></center></blockquote></td></tr>
            <tr><td align=center valign=bottom><a href="javascript:toggleall();"><b>X</b></a></td></tr>
            """, KoLMailFolder.Outbox);

        Assert.True(outbox.Recognized);
        var sent = Assert.Single(outbox.Entries);
        Assert.Equal("78734260", sent.Id);
        Assert.Equal("", sent.Sender);
        Assert.Equal("Recipient Beta (#100002)", sent.Recipient);
        Assert.Equal("To Recipient Beta (#100002)", sent.Correspondent);
        Assert.Equal("Sunday, November 29, 2026, 07:59PM", sent.Date);
    }

    [Fact]
    public void Message_quoting_the_empty_notice_or_a_bold_x_keeps_the_inbox()
    {
        var inbox = KoLMailbox.ParseInbox("""
            <b>Messages: Inbox, page 1 (2 messages)</b>
            <tr><td valign=top><input type=checkbox name=sel11></td><td class=small><b>From</b> Player<br><b>Date:</b> Monday<br><blockquote>KoL said: There are no messages in this mailbox.</blockquote></td></tr>
            <tr><td valign=top><input type=checkbox name="sel12"></td><td class=small><b>From</b> Player<br><b>Date:</b> Monday<br><blockquote>Mark it with <b>X</b> please</blockquote></td></tr>
            <tr><td align=center valign=bottom><a href="javascript:toggleall();"><b>X</b></a></td></tr>
            """);

        Assert.True(inbox.Recognized);
        Assert.Collection(inbox.Entries,
            first => Assert.Equal(("11", "KoL said: There are no messages in this mailbox."), (first.Id, first.Text)),
            second => Assert.Equal(("12", "Mark it with X please"), (second.Id, second.Text)));
    }

    [Theory]
    [InlineData("<input type=checkbox name=sel123 data-name=sel456>")]
    [InlineData("<input data-name=sel456 name=\"sel123\">")]
    [InlineData("<input type=checkbox title='example name=sel456 here' name=sel123>")]
    [InlineData("<input type=checkbox name='123'>")]
    public void Checkbox_id_comes_only_from_the_real_name_attribute(string checkbox)
    {
        var inbox = KoLMailbox.ParseInbox($"""
            <tr><td valign=top>{checkbox}</td><td class=small><b>From</b> Player<br><b>Date:</b> Monday<br><blockquote>Hi</blockquote></td></tr>
            """);

        Assert.Equal("123", Assert.Single(inbox.Entries).Id);
    }

    [Theory]
    [InlineData("<input type=checkbox name=\"sel١٢٣\">")]
    [InlineData("<input type=checkbox name=\"sel123'>")]
    [InlineData("<input type=checkbox data-name=sel123>")]
    public void Checkbox_rejects_non_ascii_digits_mismatched_quotes_and_foreign_attributes(string checkbox)
    {
        var inbox = KoLMailbox.ParseInbox($"""
            <b>Messages: Inbox, page 1 (1 message)</b>
            <tr><td valign=top>{checkbox}</td><td class=small><b>From</b> Player<br><b>Date:</b> Monday<br><blockquote>Hi</blockquote></td></tr>
            """);

        Assert.Empty(inbox.Entries);
        Assert.False(inbox.Recognized);
    }

    [Fact]
    public void Bold_x_or_valign_top_inside_a_nested_table_in_the_message_body_does_not_end_the_row()
    {
        var inbox = KoLMailbox.ParseInbox($"""
            <b>Messages: Inbox, page 1 (2 messages)</b>
            <tr><td align=center valign=bottom><a href="javascript:toggleall();"><b>X</b></a></td></tr>
            <tr><td class=small valign=top><input type=checkbox name="sel21"></td><td class=small><b>From</b> Player<br><b>Date:</b> Monday<br><blockquote>vorher<table><tr><td valign=top><b>X</b></td></tr></table>nachher</blockquote></td></tr>
            <tr><td valign=top><input type=checkbox name="sel22"></td><td>
            <b>From:</b> System<br><b>Date:</b> Tuesday<br>plain<table><tr><td valign=top><b>X</b></td></tr></table>tail
            </td></tr><tr><td><b>X</b></td></tr></table>
            """);

        Assert.True(inbox.Recognized);
        Assert.Collection(inbox.Entries,
            first => Assert.Equal(("21", "vorherXnachher"), (first.Id, first.Text)),
            second => Assert.Equal(("22", "plainXtail"), (second.Id, second.Text)));
    }

    [Fact]
    public void Zero_message_heading_is_an_empty_folder()
    {
        var empty = KoLMailbox.ParseInbox("<b>Messages: Inbox, page 1 (0 messages)</b>");

        Assert.True(empty.Recognized);
        Assert.Empty(empty.Entries);
        Assert.Equal(1, empty.Page);
        Assert.False(empty.HasNextPage);

        var saved = KoLMailbox.ParseFolder("<b>Messages: Saved, page 1 (0 messages)</b>", KoLMailFolder.Saved);
        Assert.True(saved.Recognized);
        Assert.Empty(saved.Entries);
    }

    [Theory]
    [InlineData("<b>Messages: Inbox, page 1 (0 messages)</b>", "<td valign=top>")]
    [InlineData("<b>Messages: Inbox, page 1 (1 message)</b>", "<td valign=top>")]
    [InlineData("<b>Messages: Inbox, page 1 (1 message)</b>", "<td class=small valign=top>")]
    [InlineData("<b>Messages: Inbox, page 1 (1 message)</b>", "<td>")]
    [InlineData("", "<td valign=top>")]
    public void Unparsed_message_row_quoting_the_empty_notice_is_not_an_empty_folder(string heading, string cellOpen)
    {
        var inbox = KoLMailbox.ParseInbox($"""
            {heading}
            <tr>{cellOpen}<input type=checkbox name="sel31"></td><td class=small>unexpected layout: There are no messages in this mailbox.</td></tr>
            """);

        Assert.False(inbox.Recognized);
        Assert.Empty(inbox.Entries);
    }

    [Theory]
    [InlineData("<img src='/images/itemimages/meat.gif.png'>")]
    [InlineData("<img src=/images/itemimages/meat.gif/preview.png>")]
    public void Meat_image_with_a_longer_path_is_not_an_attachment(string image)
    {
        var inbox = KoLMailbox.ParseInbox($"""
            <td valign=top><input name="101"><b>From:</b> Player<br>
            <b>Date:</b> Friday<br>{image}You gain 9 Meat.
            </td><b>X</b>
            """);

        var message = Assert.Single(inbox.Entries);
        Assert.Equal(0L, message.AttachedMeat);
        Assert.Equal("You gain 9 Meat.", message.Text);
    }

    [Theory]
    [InlineData("<img src=\"/images/itemimages/meat.gif\">")]
    [InlineData("<img src='/images/itemimages/meat.gif'>")]
    [InlineData("<img src=/images/itemimages/meat.gif alt=Meat>")]
    public void Meat_image_with_quoted_or_unquoted_src_is_an_attachment(string image)
    {
        var inbox = KoLMailbox.ParseInbox($"""
            <td valign=top><input name="101"><b>From:</b> Player<br>
            <b>Date:</b> Friday<br>Hi<br>{image}You gain 9 Meat.
            </td><b>X</b>
            """);

        var message = Assert.Single(inbox.Entries);
        Assert.Equal(9L, message.AttachedMeat);
        Assert.Equal("Hi", message.Text);
    }

    [Theory]
    [InlineData("207128307")]
    [InlineData("sel207128307")]
    [InlineData("SEL207128307")]
    public async Task Save_and_delete_post_the_sel_checkbox_field(string id)
    {
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var reader = new KoLAccountReadClient(http);

        await reader.SaveInboxMessageAsync(id, "hash");
        await reader.DeleteMailboxMessageAsync(KoLMailFolder.Saved, id, "hash");

        Assert.Equal(
            ["box=Inbox&the_action=save&sel207128307=on&pwd=hash", "box=Saved&the_action=delete&sel207128307=on&pwd=hash"],
            handler.Forms);
    }

    [Theory]
    [InlineData("sel")]
    [InlineData("selx12")]
    [InlineData("12a")]
    [InlineData("sel12 ")]
    [InlineData("box")]
    public async Task Save_and_delete_reject_invalid_message_ids(string id)
    {
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var reader = new KoLAccountReadClient(http);

        await Assert.ThrowsAsync<ArgumentException>(() => reader.SaveInboxMessageAsync(id, "hash"));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.DeleteMailboxMessageAsync(KoLMailFolder.Inbox, id, "hash"));
        Assert.Empty(handler.Forms);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Forms { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/messages.php", request.RequestUri!.AbsolutePath);
            Forms.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("<b>Messages: Inbox, page 1 (0 messages)</b>"),
                RequestMessage = request
            };
        }
    }

    [Fact]
    public async Task Inbox_reader_fetches_the_selected_page_by_get()
    {
        using var http = new HttpClient(new InboxPageHandler());
        var inbox = await new KoLAccountReadClient(http).FetchInboxPageAsync(2);

        Assert.True(inbox.Recognized);
        Assert.Equal(2, inbox.Page);
        Assert.False(inbox.HasNextPage);
        Assert.Equal("Second page", Assert.Single(inbox.Entries).Text);
    }

    [Fact]
    public async Task Inbox_reader_reports_expiry_when_redirected_to_login()
    {
        using var http = new HttpClient(new InboxPageHandler(redirectToLogin: true));
        var error = await Assert.ThrowsAsync<KoLHtmlResponseException>(
            () => new KoLAccountReadClient(http).FetchInboxPageAsync(2));

        Assert.Equal(KoLHtmlResponseKind.LoginPage, error.Kind);
    }

    private sealed class InboxPageHandler(bool redirectToLogin = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/messages.php?box=Inbox&begin=2", request.RequestUri!.PathAndQuery);
            if (redirectToLogin)
            {
                var response = new HttpResponseMessage(System.Net.HttpStatusCode.Redirect);
                response.Headers.Location = new Uri("/login.php", UriKind.Relative);
                return Task.FromResult(response);
            }

            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    <b>Messages: Inbox, page 2 (11 - 11 of 11)</b>
                    <td valign=top><input name="111"><b>From:</b> Player<br>
                    <b>Date:</b> Friday<br>Second page</td>
                    """)
            });
        }
    }
}
