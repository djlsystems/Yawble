using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Yawble.Core.Gateway;

/// <summary>
/// Yawble Agent's model calls through the Yawble Cloud model proxy: a refusal from the proxy (its JSON
/// <c>{"error":"&lt;code&gt;","message":"..."}</c>, or the OpenAI-style <c>{"error":{"code":..,"message":..}}</c>, always
/// before the first byte of an answer) is answered to the CLI as ONE sentence the run shows, with the proxy's status, and
/// logged where the gateway's credential problems go. The sign-in token is never in the sentence, the log or an exception text.
/// </summary>
public sealed partial class RunGateway
{
    /// <summary>The Kind the Yawble Cloud model source gives its upstream (the gateway log's words for it).</summary>
    internal const string YawbleCloudKind = "bearer (Yawble Cloud)";

    internal const string CloudSignedOutSentence =
        "Yawble Cloud no longer accepts yawble-agent's access on this computer; it was asked for again over the Cloud Link, so try again in a moment.";

    /// <summary>The longest cloud message (after cleaning) put in a sentence; a model name is cut shorter.</summary>
    internal const int MaxCloudMessage = 200;

    private const int MaxCloudModelName = 80;

    /// <summary>How much of a refusal's body is read; the rest is left unread (a body cut there is not read as JSON).</summary>
    internal const int MaxCloudErrorBody = 1024 * 1024;

    /// <summary>A Yawble Cloud sign-in token wherever it appears in a text the cloud sent.</summary>
    private static readonly Regex CloudTokenLike = new(@"yat_[A-Za-z0-9_\-\.~+/=]*", RegexOptions.CultureInvariant);

    /// <summary>What a refusal means: the sentence, and whom the gateway tells.</summary>
    internal enum CloudRefusalKind
    {
        SignedOut,
        /// <summary>Credit, cap, usage or plan: the person must fix it on the site (the model source is told).</summary>
        Account,
        RateLimited,
        ModelUnknown,
        ModelRefused,
        Other,
    }

    internal sealed record CloudRefusal(CloudRefusalKind Kind, string Code, string Sentence, int? RetryAfterSeconds);

    /// <summary>The proxy's code for an organization's monthly usage limit (a 402): held untimed, never a credential problem.</summary>
    internal const string MonthlyUsageLimitCode = "usage_limit";

    private async Task<bool> CloudRefusalAsync(Stream s, WireRequest head, string vhost, string pathAndQuery, byte[] requestBody,
        HttpResponseMessage response, Credential credential, bool keepAlive, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        byte[] raw;
        try
        {
            raw = await ReadBoundedAsync(response, MaxCloudErrorBody, ct);
        }
        catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            raw = [];
        }
        var site = credential.Upstream is { } up ? up.GetLeftPart(UriPartial.Authority) : "the Yawble Cloud site";
        var model = head.Method == "POST" ? GrokRequestModel(requestBody, RequestContentEncoding(head)) : null;
        var refusal = MapCloudRefusal(status, raw, string.Join(",", response.Content.Headers.ContentEncoding),
            CloudRetryAfterSeconds(response, _host.Log.Now), model, site, credential.Value);

        switch (refusal.Kind)
        {
            case CloudRefusalKind.SignedOut:
                _host.Credentials.YawbleCloudSignedOut();
                Write(GatewayEventKinds.CredentialProblem, false, vhost, head.Method, pathAndQuery, status, refusal.Sentence);
                break;
            case CloudRefusalKind.Account when refusal.Code == MonthlyUsageLimitCode:
                // This month's usage limit: not a credential to fix and no time to wait for. The run is held (untimed) until
                // the cloud accepts calls again or a person resumes it.
                _host.Credentials.YawbleCloudRefused(refusal.Code, refusal.Sentence);
                Write(GatewayEventKinds.RateLimited, false, vhost, head.Method, pathAndQuery, status,
                    RateLimitDetail(Launch.UsageReset.Unknown(Launch.UsageLimitKinds.Monthly), _host.Log.Now));
                Write(GatewayEventKinds.UpstreamError, false, vhost, head.Method, pathAndQuery, status, refusal.Sentence);
                break;
            case CloudRefusalKind.Account:
                _host.Credentials.YawbleCloudRefused(refusal.Code, refusal.Sentence);
                Write(GatewayEventKinds.CredentialProblem, false, vhost, head.Method, pathAndQuery, status, refusal.Sentence);
                break;
            case CloudRefusalKind.ModelUnknown:
                Write(GatewayEventKinds.CredentialProblem, false, vhost, head.Method, pathAndQuery, status, refusal.Sentence);
                break;
            default:
                // Rate limits (also logged as rate-limited above), a refused request and the proxy's own failures: not a
                // setting to fix, so not a credential problem.
                Write(GatewayEventKinds.UpstreamError, false, vhost, head.Method, pathAndQuery, status, refusal.Sentence);
                break;
        }

        List<KeyValuePair<string, string>> extra = [];
        if (refusal.RetryAfterSeconds is { } wait) extra.Add(new("Retry-After", wait.ToString(CultureInfo.InvariantCulture)));
        await HttpWire.RespondAsync(s, status, CloudReason(status), "application/json", Encoding.UTF8.GetBytes(Error(refusal.Sentence)), keepAlive, ct, extra);
        return keepAlive;
    }

    /// <summary>Most times a call that the cloud still rate-limits is held and sent again before its 429 goes to the CLI.</summary>
    internal const int MaxCloudRateRetries = 6;

    /// <summary>
    /// Sends a request. A Yawble Cloud call first waits for its token in the computer's one bucket (queued, not failed),
    /// and its answer feeds the bucket; a 429 that names the cloud rate limit it hit (the scope header) and has a short wait is waited out and sent again a few times before the CLI sees it.
    /// </summary>
    private async Task<HttpResponseMessage> SendPacedAsync(Func<HttpRequestMessage> build, bool cloud, CancellationToken ct)
    {
        if (!cloud)
        {
            using var plain = build();
            return await _host.Upstream.SendAsync(plain, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        for (var attempt = 0; ; attempt++)
        {
            await _host.CloudPacer.WaitAsync(_spec.RunId.ToString(CultureInfo.InvariantCulture), ct);
            using var request = build();
            var response = await _host.Upstream.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            _host.CloudPacer.Observe((int)response.StatusCode, response.Headers);
            if ((int)response.StatusCode != 429 || !response.Headers.Contains(CloudPacer.ScopeHeader) || attempt >= MaxCloudRateRetries || CloudRetryAfterSeconds(response, _host.Log.Now) is not { } wait || wait > 120)
                return response;
            response.Dispose();
        }
    }

    private static string CloudReason(int status) => status switch
    {
        402 => "Payment Required",
        429 => "Too Many Requests",
        500 => "Internal Server Error",
        504 => "Gateway Timeout",
        _ => HttpWire.Reason(status),
    };

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, int max, CancellationToken ct)
    {
        await using var from = await response.Content.ReadAsStreamAsync(ct);
        var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int n;
        while (output.Length < max && (n = await from.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, max - output.Length)), ct)) > 0)
            output.Write(buffer, 0, n);
        return output.ToArray();
    }

    /// <summary>
    /// Retry-After in whole seconds (at least 1), from its seconds or its date; null when it is missing or cannot be read.
    /// A wait over the shared Retry-After ceiling is not believed (null).
    /// </summary>
    internal static int? CloudRetryAfterSeconds(HttpResponseMessage response, DateTimeOffset now)
    {
        double? seconds = null;
        if (response.Headers.RetryAfter is { } ra)
        {
            if (ra.Delta is { } d) seconds = d.TotalSeconds;
            else if (ra.Date is { } at) seconds = (at - now).TotalSeconds;
        }
        if (seconds is null || double.IsNaN(seconds.Value)) return null;
        if (seconds.Value > Launch.UsageLimitEvidence.MaxRetryAfter.TotalSeconds) return null;
        return Math.Max(1, (int)Math.Ceiling(seconds.Value));
    }

    /// <summary>
    /// The sentence for a non-2xx answer of the Yawble Cloud proxy. <paramref name="raw"/> is its body (as much as was
    /// read, encoded as <paramref name="contentEncoding"/> says); <paramref name="model"/> the model the request named.
    /// Any text from the cloud has the token (<paramref name="secret"/>, and anything shaped like one) masked, then its
    /// control characters dropped, then is cut to length.
    /// </summary>
    internal static CloudRefusal MapCloudRefusal(int status, byte[] raw, string? contentEncoding, int? retryAfterSeconds, string? model,
        string site, string? secret)
    {
        var (code, message) = ParseCloudError(raw, contentEncoding);
        var said = CleanCloudText(message, secret, MaxCloudMessage);
        code = code?.Trim().ToLowerInvariant();
        var named = CleanCloudText(model, secret, MaxCloudModelName) is { } m ? $"the model '{m}'" : "the model";
        var fix = $"an Org Admin can {{0}} on your organization's billing page at {site}";

        // The proxy answers 401 only for the sign-in, so a 401 with another code (or none) is signed out too.
        if (code == "signed_out" || status == 401)
            return new(CloudRefusalKind.SignedOut, "signed_out", CloudSignedOutSentence, null);

        const string refused = "Yawble Agent's model call was refused: ";
        switch (code)
        {
            case "balance_empty":
                return Account(code, $"{refused}your organization's Yawble Cloud credit is used up; {string.Format(CultureInfo.InvariantCulture, fix, "buy credits")}.");
            case "cap_reached":
                return Account(code, $"{refused}the Yawble Cloud spending cap is reached (yours, your organization's or this computer's workgroup's); {string.Format(CultureInfo.InvariantCulture, fix, "raise it")}.");
            case "usage_limit":
                return Account(code, $"{refused}your organization has reached this month's Yawble Cloud usage limit for its plan; {string.Format(CultureInfo.InvariantCulture, fix, "add seats or change the plan")}.");
            case "usage_stopped":
                return Account(code, $"{refused}Yawble Cloud has stopped model usage (paused, or an invoice is overdue); see your organization's billing page at {site}, or contact support@yawble.ai.");
            case "plan_not_allowed":
                return Account(code, $"{refused}your Yawble Cloud plan does not include Yawble Agent model calls; {string.Format(CultureInfo.InvariantCulture, fix, "upgrade the plan")}.");
            case "model_unknown":
                return new(CloudRefusalKind.ModelUnknown, code,
                    $"Yawble Cloud does not offer {named} this run asked for: pick one of its models in Settings → Agents → Yawble Agent.", null);
            case "model_refused":
                return new(CloudRefusalKind.ModelRefused, code,
                    $"Yawble Cloud's model service refused the request for {named}; if the conversation is long, compact it and try again.", null);
        }
        if (code == "rate_limited" || status == 429)
        {
            var when = retryAfterSeconds is { } n ? $"try again in {n} s" : "try again shortly";
            return new(CloudRefusalKind.RateLimited, "rate_limited", $"Yawble Cloud is rate-limiting model calls; {when}.", retryAfterSeconds);
        }
        var text = $"Yawble Cloud's model proxy answered {status}";
        return new(CloudRefusalKind.Other, string.IsNullOrEmpty(code) ? status.ToString(CultureInfo.InvariantCulture) : code,
            said is null ? text + "." : $"{text}: {said}", null);

        static CloudRefusal Account(string code, string sentence) => new(CloudRefusalKind.Account, code, sentence, null);
    }

    /// <summary>
    /// The code and message of the proxy's error body: <c>{"error":"code","message":".."}</c> or
    /// <c>{"error":{"code":"..","message":".."}}</c> (property names in any case). A body that is not JSON gives its text
    /// as the message when it is plain text (not markup); an empty one gives neither.
    /// </summary>
    internal static (string? Code, string? Message) ParseCloudError(byte[] raw, string? contentEncoding)
    {
        byte[] bytes;
        try
        {
            bytes = DecodeBounded(raw, string.IsNullOrEmpty(contentEncoding) ? null : contentEncoding, MaxCloudErrorBody);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException)
        {
            return (null, null);
        }
        var span = SkipBom(bytes);
        if (span.Trim(" \t\r\n"u8).Length == 0) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(bytes.AsMemory(bytes.Length - span.Length));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, null);
            var root = doc.RootElement;
            string? code = null, message = Str(root, "message");
            if (Prop(root, "error") is { } error)
            {
                if (error.ValueKind == JsonValueKind.String) code = error.GetString();
                else if (error.ValueKind == JsonValueKind.Object)
                {
                    code = Str(error, "code") ?? Str(error, "type");
                    message = Str(error, "message") ?? message;
                }
            }
            code ??= Str(root, "code");
            return (code, message);
        }
        catch (JsonException)
        {
            var text = Encoding.UTF8.GetString(span);
            var plain = text.TrimStart();
            return (null, plain.StartsWith('<') || plain.StartsWith('{') || plain.StartsWith('[') ? null : text);
        }

        static JsonElement? Prop(JsonElement o, string name)
        {
            foreach (var p in o.EnumerateObject())
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value;
            return null;
        }

        static string? Str(JsonElement o, string name) => Prop(o, name) is { } v
            ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), _ => null }
            : null;
    }

    /// <summary>
    /// A text from the cloud as a sentence may carry it: the token masked first (the credential as given, its bare value
    /// after "Bearer ", anything shaped like a Yawble Cloud token), then control and format characters dropped and runs of
    /// white space made one space, then cut to <paramref name="max"/> characters. Null when nothing is left.
    /// </summary>
    internal static string? CleanCloudText(string? text, string? secret, int max)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (!string.IsNullOrEmpty(secret))
        {
            text = text.Replace(secret, "<redacted>", StringComparison.Ordinal);
            var bare = secret.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? secret[7..].Trim() : null;
            if (!string.IsNullOrEmpty(bare)) text = text.Replace(bare, "<redacted>", StringComparison.Ordinal);
        }
        text = CloudTokenLike.Replace(text, "<redacted>");
        var sb = new StringBuilder(Math.Min(text.Length, max + 1));
        var space = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                space = sb.Length > 0;
                continue;
            }
            var cat = char.GetUnicodeCategory(c);
            if (cat is UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned) continue;
            if (space) sb.Append(' ');
            space = false;
            sb.Append(c);
            if (sb.Length > max) break;
        }
        if (sb.Length == 0) return null;
        return sb.Length > max ? sb.ToString(0, max).TrimEnd() + "…" : sb.ToString();
    }
}
