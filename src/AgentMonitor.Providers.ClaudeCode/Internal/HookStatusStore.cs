using System.Text.Json;
using System.Text.Json.Serialization;
using AgentMonitor.Core.Diagnostics;

namespace AgentMonitor.Providers.ClaudeCode.Internal;

/// <summary>A status marker written by the hook sink for one session.</summary>
internal sealed class HookStatusRecord
{
    [JsonPropertyName("sessionId")] public string? SessionId { get; set; }

    /// <summary>The hook event name: Stop, Notification, UserPromptSubmit, ...</summary>
    [JsonPropertyName("event")] public string? Event { get; set; }

    /// <summary>Optional message, e.g. a Notification's text.</summary>
    [JsonPropertyName("message")] public string? Message { get; set; }

    /// <summary>
    /// What a Notification was for, e.g. "permission_prompt" or "idle_prompt". Missing from
    /// older versions of Claude Code, and from markers written by older versions of the sink.
    /// </summary>
    [JsonPropertyName("notificationType")] public string? NotificationType { get; set; }

    [JsonPropertyName("timestamp")] public DateTimeOffset? Timestamp { get; set; }
}

/// <summary>Reads hook status markers written by the hook sink. Returns null when
/// hooks aren't installed or no event has fired for a session yet.</summary>
internal sealed class HookStatusStore
{
    private readonly ClaudePaths _paths;

    public HookStatusStore(ClaudePaths paths) => _paths = paths;

    /// <summary>True if the hook status directory exists (hooks have run at least once).</summary>
    public bool IsActive => Directory.Exists(_paths.HookStatusDir);

    /// <summary>
    /// Deletes markers that haven't been written for a while. They're normally removed
    /// when a session ends, but that's missed if it's killed or the hook doesn't run.
    /// </summary>
    /// <param name="maxAge">How long ago a marker has to have been written</param>
    /// <param name="openSessions">IDs of sessions whose markers should be kept whatever their age</param>
    public void DeleteOld(TimeSpan maxAge, IReadOnlySet<string> openSessions)
    {
        if (!Directory.Exists(_paths.HookStatusDir)) return;

        try
        {
            var cutoff = DateTime.UtcNow - maxAge;
            foreach (var file in Directory.GetFiles(_paths.HookStatusDir, "*.json"))
            {
                if (openSessions.Contains(Path.GetFileNameWithoutExtension(file))) continue;
                if (File.GetLastWriteTimeUtc(file) < cutoff) TryDelete(file);
            }
        }
        catch (Exception ex)
        {
            Problems.Report("claude/hook-cleanup", $"Couldn't clean up {_paths.HookStatusDir}", ex);
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex)
        {
            Problems.Report("claude/hook-delete", $"Couldn't delete {file}", ex);
        }
    }

    public HookStatusRecord? TryRead(string sessionId)
    {
        var file = _paths.HookStatusFile(sessionId);
        if (!File.Exists(file))
            return null;

        try
        {
            using var stream = new FileStream(
                file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<HookStatusRecord>(stream);
        }
        catch (Exception ex)
        {
            Problems.Report("claude/hook-read", $"Couldn't read {file}", ex, mayBeTemporary: true);
            return null;
        }
    }
}
