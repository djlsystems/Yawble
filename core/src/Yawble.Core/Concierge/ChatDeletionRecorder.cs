using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yawble.Core.Concierge;

/// <summary>One deleted chat: what is recorded. The key (chat id and time) says whether two records are the same deletion.</summary>
public sealed record ChatDeletion(string ChatId, string Title, string Who, string Via, string At, string Computer)
{
    public string Key => ChatId + "|" + At;

    /// <summary>The title as shown in a local line.</summary>
    public string TitleShown => string.IsNullOrWhiteSpace(Title) ? "(untitled)" : Title;
}

/// <summary>
/// Records every deletion of a desktop Concierge chat (the chat id, its title, who, when, which computer). On a computer
/// attached to an organization the record goes to the cloud (POST /api/link/concierge-chat-deletions): it is kept in a
/// file first, so it survives a restart, and is removed only when the cloud answered 200 (or 400, which a resend would
/// not mend); a record the cloud could not be reached for is sent on the next connect, in the order it was made, once.
/// On a computer that is not attached the record is one local audit line instead. The chat's messages are never sent.
/// </summary>
public sealed class ChatDeletionRecorder
{
    public const string Route = "api/link/concierge-chat-deletions";

    private readonly string _queuePath;
    private readonly Func<bool> _attached;
    private readonly Func<ChatDeletion, CancellationToken, Task<int>> _post;
    private readonly Action<ChatDeletion> _audit;
    private readonly TimeProvider _clock;
    private readonly string _computer;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _flushing = new(1, 1);

    /// <param name="queuePath">The file the unsent records are kept in.</param>
    /// <param name="attached">Whether this computer is attached to an organization (connected or not).</param>
    /// <param name="post">Sends one record; the HTTP status the cloud answered, or 0 when it could not be reached.</param>
    /// <param name="audit">Writes the local audit line of an unattached computer.</param>
    public ChatDeletionRecorder(string queuePath, Func<bool> attached, Func<ChatDeletion, CancellationToken, Task<int>> post,
        Action<ChatDeletion> audit, TimeProvider? clock = null, string? computer = null)
    {
        _queuePath = queuePath;
        _attached = attached;
        _post = post;
        _audit = audit;
        _clock = clock ?? TimeProvider.System;
        _computer = computer ?? Environment.MachineName;
    }

    /// <summary>A chat was deleted. <paramref name="title"/> may be missing: the record then carries an empty title.</summary>
    public Task RecordAsync(string chatId, string? title, string who, string via, CancellationToken ct = default)
    {
        var d = new ChatDeletion(chatId, title?.Trim() ?? "", who, via,
            _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture), _computer);
        if (!_attached())
        {
            _audit(d);
            return Task.CompletedTask;
        }
        lock (_lock)
        {
            var queue = Load();
            if (queue.All(q => q.Key != d.Key)) queue.Add(d);
            Save(queue);
        }
        return FlushAsync(ct);
    }

    /// <summary>The records still waiting for the cloud.</summary>
    public IReadOnlyList<ChatDeletion> Pending()
    {
        lock (_lock) return Load();
    }

    /// <summary>
    /// Sends the waiting records, oldest first, one run at a time. 200 or 400 removes a record; anything else (unreachable,
    /// 401, a server error) keeps it and stops until the next connect.
    /// </summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        await _flushing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<ChatDeletion> queue;
            lock (_lock) queue = Load();
            foreach (var d in queue)
            {
                int status;
                try { status = await _post(d, ct).ConfigureAwait(false); }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException) { return; }
                if (status is not (200 or 400)) return;
                lock (_lock)
                {
                    var now = Load();
                    if (now.RemoveAll(q => q.Key == d.Key) > 0) Save(now);
                }
            }
        }
        finally
        {
            _flushing.Release();
        }
    }

    /// <summary>The request body for one record: the four fields the cloud's contract names.</summary>
    public static JsonObject Body(ChatDeletion d) => new()
    {
        ["chatId"] = d.ChatId,
        ["title"] = d.Title,
        ["deletedBy"] = d.Who,
        ["deletedAt"] = d.At,
    };

    /// <summary>Sends one record to the cloud with this computer's bearer; the status it answered, 0 when not attached.</summary>
    public static async Task<int> PostAsync(HttpClient http, Func<(Uri Site, string Bearer)?> endpoint, ChatDeletion d, CancellationToken ct)
    {
        if (endpoint() is not { } e) return 0;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(e.Site, Route))
        {
            Content = new StringContent(Body(d).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", e.Bearer);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        return (int)response.StatusCode;
    }

    private List<ChatDeletion> Load()
    {
        try
        {
            if (!File.Exists(_queuePath)) return [];
            return JsonSerializer.Deserialize<List<ChatDeletion>>(File.ReadAllText(_queuePath)) ?? [];
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private void Save(List<ChatDeletion> queue)
    {
        var dir = Path.GetDirectoryName(_queuePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = _queuePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(queue));
        File.Move(temp, _queuePath, overwrite: true);
    }
}
