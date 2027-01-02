using System.Net;
using System.Net.Http.Headers;

namespace Yawble.Core.Credentials;

/// <summary>
/// Whether GitHub still accepts Copilot CLI's stored token (one GET of https://api.github.com/user, from the host, the
/// call Copilot itself makes first). A token GitHub rejects is reported before a run is spent on it: the person signs
/// in again in their own terminal. A network problem is not a rejection (the run then decides).
/// </summary>
public static class CopilotSignInCheck
{
    private static readonly HttpClient s_http = new() { Timeout = TimeSpan.FromSeconds(10) };

    private static int s_realRequests;

    /// <summary>The check's one HTTP send: the real client, counting each request it is given.</summary>
    internal static readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> RealSend = (request, ct) =>
    {
        Interlocked.Increment(ref s_realRequests);
        return s_http.SendAsync(request, ct);
    };

    /// <summary>
    /// How the check sends its request: <see cref="RealSend"/> unless a test put a fake in its place (and puts the real
    /// one back when done), so a test can drive a Copilot launch with GitHub's answer faked and no request leaving.
    /// </summary>
    internal static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Send
    {
        get => s_testSend.Value ?? RealSend;
        set => s_testSend.Value = value;
    }

    // A replacement lives in the setting test's own async flow, so tests that replace it can run side by side.
    private static readonly AsyncLocal<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>?> s_testSend = new();

    /// <summary>How many requests have gone to the real client in this process.</summary>
    internal static int RealRequests => Volatile.Read(ref s_realRequests);

    public const string Expired =
        "GitHub Copilot's sign-in on this computer has expired or was revoked (GitHub answered 401). Run 'copilot' in your own terminal and sign in again with /login.";

    /// <summary>True only when GitHub answered 401 for this token. A refusal is remembered and an acceptance clears it (<see cref="CopilotRefusedSignIn"/>).</summary>
    public static async Task<bool> IsRejectedAsync(string token, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/user");
            request.Headers.Authorization = new AuthenticationHeaderValue("token", token);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("yawble", CoreInfo.Version));
            using var response = await Send(request, ct);
            if (response.IsSuccessStatusCode) CopilotRefusedSignIn.Current.Accepted(token);
            if (response.StatusCode != HttpStatusCode.Unauthorized) return false;
            CopilotRefusedSignIn.Current.Refused(token);
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }
}
