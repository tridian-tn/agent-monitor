using System.Text.Json;
using AgentMonitor.Core.Diagnostics;

namespace AgentMonitor.Providers.ClaudeCode.Internal;

/// <summary>Reads the live session registry from <c>~/.claude/sessions</c>.</summary>
internal sealed class SessionRegistryReader
{
    private readonly ClaudePaths _paths;

    public SessionRegistryReader(ClaudePaths paths) => _paths = paths;

    public IReadOnlyList<SessionRecord> Read() => Read(out _);

    /// <summary>Reads every session in the registry, skipping any that can't be read.</summary>
    /// <param name="complete">False if anything was skipped, so an open session may be missing</param>
    /// <returns>The sessions that could be read</returns>
    public IReadOnlyList<SessionRecord> Read(out bool complete)
    {
        complete = false;
        var result = new List<SessionRecord>();
        if (!Directory.Exists(_paths.SessionsDir))
        {
            if (_paths.Exists)
            {
                Problems.Report("claude/no-registry", $"Claude Code's session folder isn't at {_paths.SessionsDir}");
            }

            return result;
        }

        string[] files;
        try
        {
            files = Directory.GetFiles(_paths.SessionsDir, "*.json");
        }
        catch (Exception ex)
        {
            Problems.Report("claude/registry-list", $"Couldn't list {_paths.SessionsDir}", ex, mayBeTemporary: true);
            return result;
        }

        complete = true;
        foreach (var file in files)
        {
            try
            {
                // Claude Code has to be able to replace or delete the file while we read it.
                using var stream = new FileStream(
                    file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var record = JsonSerializer.Deserialize<SessionRecord>(stream);
                if (record is { Pid: > 0, SessionId.Length: > 0 })
                {
                    result.Add(record);
                }
                else
                {
                    complete = false;
                    Problems.Report("claude/registry-ids", $"No process or session ID in {file}");
                }
            }
            catch (Exception ex)
            {
                // Skip files that are partially written or locked this tick.
                complete = false;
                Problems.Report("claude/registry-read", $"Couldn't read {file}", ex, mayBeTemporary: true);
            }
        }

        return result;
    }
}
