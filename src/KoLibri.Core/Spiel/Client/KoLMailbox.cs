using System.Net;
using System.Globalization;
using System.Text.RegularExpressions;
using KoLibri.Core.Basis;

namespace KoLibri.Core.Spiel;

public sealed record KoLMailEntry(string Id, string Sender, string Date, string Text)
{
    public string? Recipient { get; init; }
    public long AttachedMeat { get; init; }
    public bool HasAttachedMeat => AttachedMeat > 0;
    public string AttachedMeatLabel => $"{AttachedMeat:N0} Meat";
    public string Correspondent => Recipient is null ? Sender : $"To {Recipient}";
}

public sealed record KoLMailboxSnapshot(bool Recognized, IReadOnlyList<KoLMailEntry> Entries)
{
    public int Page { get; init; } = 1;
    public bool HasNextPage { get; init; }
}

public enum KoLMailFolder { Inbox, Saved, Outbox }

public sealed record KoLMailAttachment(int ItemId, int Quantity);

public static partial class KoLMailbox
{
    private static readonly KoLSecurityPolicy DefaultSecurityPolicy = new();

    /// <summary>Creates an allowlisted KMail client that owns the supplied handler and never follows redirects.</summary>
    public static HttpClient CreateTrustedClient(HttpMessageHandler inner, KoLSecurityPolicy? policy = null, Uri? baseAddress = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        policy ??= DefaultSecurityPolicy;
        policy.Validate();
        if (baseAddress is not null) policy.EnsureAllowed(baseAddress, "KMail send");
        KoLAllowlistHandler.EnsureNoAutoRedirect(inner);
        var http = new HttpClient(new KoLAllowlistHandler(inner, policy)) { BaseAddress = baseAddress };
        KoLAllowlistHandler.MarkTrusted(http);
        return http;
    }

    public static KoLMailboxSnapshot ParseInbox(string html) => ParseFolder(html, KoLMailFolder.Inbox);

    internal static KoLMailboxSnapshot ParseFolder(string html, KoLMailFolder folder)
    {
        ArgumentNullException.ThrowIfNull(html);
        var rows = new List<KoLMailEntry>();
        var sawMessageCheckbox = false;
        foreach (var cell in MessageCells(html))
        {
            var header = Checkbox().Match(cell);
            if (!header.Success) continue;
            sawMessageCheckbox = true;
            var mail = MailText().Match(cell[(header.Index + header.Length)..]);
            if (!mail.Success) continue;
            var correspondent = Whitespace().Replace(
                CorrespondentLinks().Replace(Clean(mail.Groups["contact"].Value), " "), " ").Trim();
            var body = mail.Groups["text"].Value;
            var outgoing = folder == KoLMailFolder.Outbox;
            long attachedMeat = 0;
            if (!outgoing)
            {
                var attachment = MeatAttachment().Match(body);
                if (attachment.Success && long.TryParse(attachment.Groups["amount"].Value,
                    NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out attachedMeat) && attachedMeat > 0)
                    body = body.Remove(attachment.Index, attachment.Length);
            }
            rows.Add(new KoLMailEntry(header.Groups["id"].Value, outgoing ? "" : correspondent,
                Clean(mail.Groups["date"].Value), Clean(body))
            {
                Recipient = outgoing ? correspondent : null,
                AttachedMeat = attachedMeat
            });
        }
        var heading = FolderHeading().Matches(html).FirstOrDefault(match =>
            match.Groups["folder"].Value.Equals(folder.ToString(), StringComparison.OrdinalIgnoreCase));
        var headingReportsMessages = heading is not null
            && ((int.TryParse(heading.Groups["count"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var headingCount) && headingCount > 0)
                || (int.TryParse(heading.Groups["total"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var headingTotal) && headingTotal > 0));

        // Only a page without any message row or positive message count may short-circuit: a message quoting
        // this sentence (parsed or not) must not hide real rows or pass an unreadable page off as empty.
        if (rows.Count == 0 && !sawMessageCheckbox && !headingReportsMessages && !Checkbox().IsMatch(html)
            && html.Contains("There are no messages in this mailbox.", StringComparison.OrdinalIgnoreCase))
            return new(true, Array.Empty<KoLMailEntry>());

        if (heading is null && folder != KoLMailFolder.Inbox)
            return new(false, Array.Empty<KoLMailEntry>());
        var page = int.TryParse(heading?.Groups["page"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            && number > 0 ? number : 1;

        // "Messages: Inbox, page 1 (0 messages)" is an empty folder even without the notice sentence.
        if (rows.Count == 0 && !sawMessageCheckbox && !Checkbox().IsMatch(html) && heading is not null
            && int.TryParse(heading.Groups["count"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count == 0)
            return new(true, Array.Empty<KoLMailEntry>()) { Page = page };

        return new(rows.Count > 0, rows)
        {
            Page = page,
            HasNextPage = int.TryParse(heading?.Groups["last"].Value, out var last)
                && int.TryParse(heading?.Groups["total"].Value, out var total) && last < total
        };
    }

    public static Task<bool> SendTextAsync(
        HttpClient http, string sessionHash, string recipient, string message,
        CancellationToken cancellationToken = default)
        => SendAsync(http, sessionHash, recipient, message, [], 0, cancellationToken);

    public static Task<bool> SendAsync(
        HttpClient http, string sessionHash, string recipient, string message,
        IReadOnlyList<KoLMailAttachment> attachments, long meat, CancellationToken cancellationToken = default)
        => SendAsync(http, sessionHash, recipient, message, attachments, meat, DefaultSecurityPolicy, cancellationToken);

    public static Task<bool> SendAsync(
        HttpClient http, string sessionHash, string recipient, string message,
        IReadOnlyList<KoLMailAttachment> attachments, long meat, KoLSecurityPolicy securityPolicy, CancellationToken cancellationToken)
        => SendAsync(http, sessionHash, recipient, message, attachments, meat, securityPolicy, new(), cancellationToken);

    private static async Task<bool> SendAsync(
        HttpClient http, string sessionHash, string recipient, string message,
        IReadOnlyList<KoLMailAttachment> attachments, long meat, KoLSecurityPolicy securityPolicy,
        System.Runtime.CompilerServices.StrongBox<bool> dispatched, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(securityPolicy);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(recipient);
        ArgumentNullException.ThrowIfNull(attachments);
        ArgumentOutOfRangeException.ThrowIfNegative(meat);
        if (attachments.Count > 11 || attachments.Any(item => item.ItemId <= 0 || item.Quantity <= 0)
            || attachments.Select(item => item.ItemId).Distinct().Count() != attachments.Count)
            throw new ArgumentException("Use up to 11 distinct items with positive IDs and quantities.", nameof(attachments));
        if (attachments.Count == 0 && meat == 0)
            ArgumentException.ThrowIfNullOrWhiteSpace(message);

        if (!KoLAllowlistHandler.IsTrusted(http))
            throw new KoLSecurityException("KMail requires an allowlisted client with automatic redirects disabled.");
        if (http.BaseAddress is { } baseAddress) securityPolicy.EnsureAllowed(baseAddress, "KMail send");
        var endpoint = new Uri(http.BaseAddress ?? new Uri("https://www.kingdomofloathing.com/"), "sendmessage.php");
        securityPolicy.EnsureAllowed(endpoint, "KMail send");
        var fields = new Dictionary<string, string>
        {
            ["action"] = "send",
            ["towho"] = recipient.Trim(),
            ["message"] = message,
            ["savecopy"] = "on",
            ["pwd"] = sessionHash
        };
        for (var index = 0; index < attachments.Count; index++)
        {
            var suffix = (index + 1).ToString(CultureInfo.InvariantCulture);
            fields["whichitem" + suffix] = attachments[index].ItemId.ToString(CultureInfo.InvariantCulture);
            fields["howmany" + suffix] = attachments[index].Quantity.ToString(CultureInfo.InvariantCulture);
        }
        if (meat > 0)
            fields["sendmeat"] = meat.ToString(CultureInfo.InvariantCulture);

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(fields) };
        request.Options.Set(KoLAllowlistHandler.DispatchedKey, dispatched);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var responseUri = response.RequestMessage?.RequestUri ?? endpoint;
            securityPolicy.EnsureResponseUri(endpoint, responseUri);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                responseUri = securityPolicy.ResolveRedirect(endpoint, location.OriginalString);
            if (responseUri.AbsolutePath.EndsWith("/login.php", StringComparison.OrdinalIgnoreCase))
                throw new KoLHtmlResponseException(KoLHtmlResponseKind.LoginPage, "KoL redirected the KMail send to login.");
            var html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (KoLHtmlResponseClassifier.Classify(html) == KoLHtmlResponseKind.LoginPage)
                throw new KoLHtmlResponseException(KoLHtmlResponseKind.LoginPage, "KoL returned a login page for the KMail send.");
            response.EnsureSuccessStatusCode();
            return SentConfirmation().IsMatch(html);
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested && dispatched.Value)
        {
            throw new KoLMailCanceledAfterSendException(exception, cancellationToken);
        }
    }

    /// <summary>
    /// Once the POST is on its way, a lost reply, a timeout, a 5xx or an
    /// unreadable answer is <see cref="KoLMailSendOutcome.Unconfirmed"/> (the mail may have arrived), never "not sent".
    /// A clear HTTP refusal or a timeout before dispatch is <see cref="KoLMailSendOutcome.NotSent"/>.
    /// Argument errors, caller cancellation, login pages and security violations propagate to the caller.
    /// </summary>
    public static Task<KoLMailSendOutcome> SendWithOutcomeAsync(
        HttpClient http, string sessionHash, string recipient, string message,
        IReadOnlyList<KoLMailAttachment> attachments, long meat, CancellationToken cancellationToken = default)
        => SendWithOutcomeAsync(http, sessionHash, recipient, message, attachments, meat, DefaultSecurityPolicy, cancellationToken);

    public static async Task<KoLMailSendOutcome> SendWithOutcomeAsync(
        HttpClient http, string sessionHash, string recipient, string message,
        IReadOnlyList<KoLMailAttachment> attachments, long meat, KoLSecurityPolicy securityPolicy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        cancellationToken.ThrowIfCancellationRequested();
        var dispatched = new System.Runtime.CompilerServices.StrongBox<bool>();
        try
        {
            return await SendAsync(http, sessionHash, recipient, message, attachments, meat, securityPolicy, dispatched, cancellationToken).ConfigureAwait(false)
                ? KoLMailSendOutcome.Sent : KoLMailSendOutcome.Unconfirmed;
        }
        catch (ArgumentException) { throw; }
        catch (KoLHtmlResponseException) { throw; }
        catch (KoLSecurityException) { throw; }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (!dispatched.Value) { return KoLMailSendOutcome.NotSent; }
        catch (HttpRequestException e) when (e.StatusCode is { } code && (int)code is >= 400 and < 500 && (int)code != 408 && (int)code != 429)
        {
            return KoLMailSendOutcome.NotSent;                      // KoL answered with a client-error status: refused
        }
        catch
        {
            return KoLMailSendOutcome.Unconfirmed;                  // reply lost after the POST: unknown
        }
    }

    // Live KoL: <center><table><tr><td><img src=".../itemimages/meat.gif" ...></td><td valign=center>You gain 3,000,000 Meat.</td></tr></table></center>
    // The src value must end right after meat.gif (matching quotes or an unquoted value followed by whitespace or tag close), so meat.gif.png and meat.gif/preview.png are not attachments.
    [GeneratedRegex("""(?:<center>\s*<table\b[^>]*>\s*<tr>\s*<td\b[^>]*>\s*)?<img\b(?:\s+(?!src\s*=)[a-z0-9_:-]+(?:\s*=\s*(?:"[^"]*"|'[^']*'|[^\s"'=<>`]+))?)*\s+src\s*=\s*(?:"(?:https?://(?:[a-z0-9-]+\.cloudfront\.net|images\.kingdomofloathing\.com|s3\.amazonaws\.com/images\.kingdomofloathing\.com)|/images)/itemimages/meat\.gif"|'(?:https?://(?:[a-z0-9-]+\.cloudfront\.net|images\.kingdomofloathing\.com|s3\.amazonaws\.com/images\.kingdomofloathing\.com)|/images)/itemimages/meat\.gif'|(?:https?://(?:[a-z0-9-]+\.cloudfront\.net|images\.kingdomofloathing\.com|s3\.amazonaws\.com/images\.kingdomofloathing\.com)|/images)/itemimages/meat\.gif(?=\s|/?>))[^>]*>(?:\s*</td>\s*<td\b[^>]*>)?\s*You gain (?<amount>[0-9,]+) Meat\b\.?(?:\s*</td>\s*</tr>\s*</table>\s*</center>)?""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex MeatAttachment();

    [GeneratedRegex(@"<center>\s*Message\s+(?:successfully\s+)?sent\b", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex SentConfirmation();

    [GeneratedRegex(@"Messages:\s*(?<folder>Inbox|Saved|Outbox),\s*page\s+(?<page>[0-9]+)\s*\(\s*(?:[0-9]+\s*-\s*(?<last>[0-9]+)\s+of\s+(?<total>[0-9]+)|(?<count>[0-9]+)\s+messages?)\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex FolderHeading();

    private static string Clean(string html)
        => WebUtility.HtmlDecode(Tags().Replace(LineBreak().Replace(html, "\n"), "")).Trim();

    /// <summary>
    /// Slices the HTML after each checkbox cell (<c>&lt;td ... valign=top&gt;</c>) up to the next top-level checkbox cell or the mailbox footer.
    /// The toggle-all footer link always ends a row; another <c>valign=top</c> cell or bare <c>&lt;b&gt;X&lt;/b&gt;</c> footer only ends it outside the
    /// message's own <c>&lt;blockquote&gt;</c>/<c>&lt;table&gt;</c> nesting, so nested tables inside a message stay message text.
    /// </summary>
    private static IEnumerable<string> MessageCells(string html)
    {
        for (var start = RowStart().Match(html); start.Success;)
        {
            var bodyStart = start.Index + start.Length;
            var end = html.Length;
            var depth = 0;
            for (var token = CellToken().Match(html, bodyStart); token.Success; token = token.NextMatch())
            {
                if (((token.Groups["row"].Success || token.Groups["bare"].Success) && depth == 0)
                    || token.Groups["footer"].Success)
                {
                    end = token.Index;
                    break;
                }
                if (token.Groups["nest"].Success)
                    depth = token.Groups["close"].Success ? Math.Max(0, depth - 1) : depth + 1;
            }
            yield return html[bodyStart..end];
            start = RowStart().Match(html, end);
        }
    }

    [GeneratedRegex("""<td\b(?:\s+(?!valign\s*=)[a-z0-9_:-]+(?:\s*=\s*(?:"[^"]*"|'[^']*'|[^\s"'=<>`]+))?)*\s+valign\s*=\s*(?:"top"|'top'|top(?=\s|/?>))[^>]*>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex RowStart();

    // row: next checkbox cell; footer: KoL's toggle-all cell; bare: synthetic "<td><b>X</b>" footer; nest: blockquote/table tags.
    [GeneratedRegex("""(?<row><td\b(?:\s+(?!valign\s*=)[a-z0-9_:-]+(?:\s*=\s*(?:"[^"]*"|'[^']*'|[^\s"'=<>`]+))?)*\s+valign\s*=\s*(?:"top"|'top'|top(?=\s|/?>))[^>]*>)|(?<footer>(?:<td\b[^>]*>\s*)?<a\b[^>]*javascript:toggleall\(\)[^>]*>\s*<b>X</b>\s*</a>)|(?<bare></td>\s*(?:</tr>\s*<tr\b[^>]*>\s*<td\b[^>]*>\s*)?<b>X</b>)|<(?<close>/)?(?<nest>blockquote|table)\b[^>]*>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CellToken();

    // Live KoL names the checkbox sel<id>; only the ASCII digits of a real name attribute (never inside another attribute's value) become the entry ID.
    [GeneratedRegex("""<input\b(?:\s+(?!name\s*=)[a-z0-9_:-]+(?:\s*=\s*(?:"[^"]*"|'[^']*'|[^\s"'=<>`]+))?)*\s+name\s*=\s*(?:"(?:sel)?(?<id>[0-9]+)"|'(?:sel)?(?<id>[0-9]+)'|(?:sel)?(?<id>[0-9]+)(?=\s|/?>))[^>]*>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Checkbox();

    [GeneratedRegex("""<b>\s*(?:From|To):?\s*</b>\s*(?<contact>.*?)<b>\s*Date:?\s*</b>\s*(?<date>.*?)(?:<br\s*/?>|</td>)(?<text>.*)""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline, 1000)]
    private static partial Regex MailText();

    // <center> opens KoL's item and Meat attachment tables; it starts a new line in the plain text.
    [GeneratedRegex("""<br\s*/?>|</p>|<center\b[^>]*>""", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex LineBreak();

    [GeneratedRegex("""<[^>]+>""", RegexOptions.None, 1000)]
    private static partial Regex Tags();

    [GeneratedRegex("""\[\s*(?:reply|quoted)\s*\]""", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex CorrespondentLinks();

    [GeneratedRegex("""\s+""", RegexOptions.None, 1000)]
    private static partial Regex Whitespace();
}

/// <summary>The caller cancelled after starting the KMail POST. Delivery may have occurred.</summary>
public sealed class KoLMailCanceledAfterSendException(OperationCanceledException inner, CancellationToken cancellationToken)
    : OperationCanceledException("KMail delivery is unknown because the send was cancelled.", inner, cancellationToken);

/// <summary>Result of a KMail send whose POST may have reached KoL.</summary>
public enum KoLMailSendOutcome
{
    /// <summary>KoL showed its "Message sent" confirmation.</summary>
    Sent,
    /// <summary>KoL certainly refused it.</summary>
    NotSent,
    /// <summary>The POST went out but the answer is missing or unreadable: the mail may have arrived.</summary>
    Unconfirmed
}
