using System.Text.Json;
using System.Text.Json.Serialization;
using LocalPilot.Acp.Workspace;

namespace LocalPilot.Acp.Chat;

/// <summary>A chat this client started: the agent saves its conversation, <c>session/load</c> brings it back.</summary>
public sealed record ChatThread(string SessionId, string Title, string Folder, DateTimeOffset Updated)
{
    /// <summary>A favourite (pinned chats list first).</summary>
    public bool Pinned { get; init; }

    /// <summary>The matching line of a search hit; empty otherwise.</summary>
    public string Snippet { get; init; } = string.Empty;
}

/// <summary>
/// The chats started from this client, newest first, kept in a small JSON file. ACP has no <c>session/list</c>, so the
/// client remembers its own sessions (the agent keeps the conversations per folder). Thread-safe.
/// </summary>
public sealed class ChatThreads
{
    public const int MaxThreads = 50;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly object gate = new();
    private readonly string? file;
    private List<ChatThread> threads = new();

    /// <param name="file">Where the list is kept; null keeps it in memory only.</param>
    public ChatThreads(string? file)
    {
        this.file = file;
        this.threads = Load(file);
    }

    public event Action? Changed;

    /// <summary>The chats of <paramref name="folder"/>, newest first.</summary>
    public IReadOnlyList<ChatThread> For(string? folder)
    {
        lock (this.gate)
        {
            return this.threads.Where(t => WorkspaceFolder.SameFolder(t.Folder, folder)).OrderByDescending(t => t.Updated).ToList();
        }
    }

    /// <summary>Records a chat's first prompt (or bumps it to the top); the title is kept once set.</summary>
    public void Touch(string sessionId, string folder, string prompt, DateTimeOffset now)
    {
        lock (this.gate)
        {
            int i = this.threads.FindIndex(t => t.SessionId == sessionId);
            if (i >= 0)
            {
                this.threads[i] = this.threads[i] with { Updated = now };
            }
            else
            {
                this.threads.Add(new ChatThread(sessionId, Composer.TitleFrom(prompt), folder, now));
                if (this.threads.Count > MaxThreads)
                {
                    this.threads = this.threads.OrderByDescending(t => t.Updated).Take(MaxThreads).ToList();
                }
            }

            this.SaveLocked();
        }

        this.Changed?.Invoke();
    }

    /// <summary>Forgets a chat (for example when the agent no longer has it).</summary>
    public void Remove(string sessionId)
    {
        lock (this.gate)
        {
            if (this.threads.RemoveAll(t => t.SessionId == sessionId) == 0)
            {
                return;
            }

            this.SaveLocked();
        }

        this.Changed?.Invoke();
    }

    private void SaveLocked()
    {
        if (this.file is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(this.file)!);
            File.WriteAllText(this.file, JsonSerializer.Serialize(this.threads, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The list is a convenience: a failed save loses history, never the chat.
        }
    }

    private static List<ChatThread> Load(string? file)
    {
        try
        {
            if (file is not null && File.Exists(file))
            {
                return JsonSerializer.Deserialize<List<ChatThread>>(File.ReadAllText(file), Json)?.Where(t => !string.IsNullOrEmpty(t.SessionId)).ToList() ?? new();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // A damaged file starts an empty list.
        }

        return new();
    }
}
