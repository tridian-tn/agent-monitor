using System.Text.Json;
using System.Text.Json.Nodes;
using AgentMonitor.Core.Diagnostics;

namespace AgentMonitor.Tray;

/// <summary>How much of the hook setup is in Claude Code's settings.</summary>
internal enum HookInstallState
{
    NotInstalled,

    /// <summary>Some of our hooks are missing, or they run a copy of the app in another folder.</summary>
    NeedsReinstall,

    Installed,
}

/// <summary>
/// Installs and removes the Agent Monitor hook entries in Claude Code's
/// user <c>settings.json</c>. Keeps everything else in the file, takes a backup before
/// writing, and refuses to write if it can't make sense of what's already there.
/// </summary>
internal sealed class HookInstaller
{
    private const string SinkExeName = "AgentMonitor.HookSink.exe";

    private static readonly string[] Events =
    {
        "UserPromptSubmit", "Stop", "Notification", "SessionEnd",
    };

    public string SettingsPath { get; }
    public string? SinkExePath { get; }

    public HookInstaller()
    {
        var root = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        SettingsPath = Path.Combine(root, "settings.json");
        SinkExePath = ResolveSinkExe();
    }

    /// <summary>The quoted command Claude Code will run for each hook event.</summary>
    public string? Command => SinkExePath is null ? null : $"\"{SinkExePath}\"";

    public bool CanInstall => SinkExePath is not null;

    public HookInstallState GetState()
    {
        if (Command is null) return HookInstallState.NotInstalled;

        try
        {
            if (ReadSettings()["hooks"] is not JsonObject hooks) return HookInstallState.NotInstalled;

            var ours = Events.Select(e => OurCommands(hooks[e] as JsonArray).ToList()).ToList();
            if (ours.All(commands => commands.Count == 0)) return HookInstallState.NotInstalled;

            return ours.All(commands => commands.Count == 1 && IsCurrent(commands[0]))
                ? HookInstallState.Installed
                : HookInstallState.NeedsReinstall;
        }
        catch (Exception ex)
        {
            Problems.Report("hooks/state", "Couldn't check whether hooks are installed", ex);
            return HookInstallState.NotInstalled;
        }
    }

    /// <summary>
    /// Adds our hook to each event, replacing any left by a copy of the app in another folder.
    /// </summary>
    /// <returns>True if the previous settings were backed up</returns>
    /// <exception cref="InvalidOperationException">
    /// The sink is missing, or the settings file isn't in a form we can safely change.
    /// </exception>
    public bool Install()
    {
        if (Command is null) throw new InvalidOperationException("Hook sink executable not found.");

        var root = ReadSettings();
        var hooks = GetOrAdd(root, "hooks", new JsonObject());

        foreach (var evt in Events)
        {
            var groups = GetOrAdd(hooks, evt, new JsonArray());
            RemoveOurs(groups);
            groups.Add(new JsonObject
            {
                ["hooks"] = new JsonArray
                {
                    new JsonObject { ["type"] = "command", ["command"] = Command },
                },
            });
        }

        return WriteSettings(root);
    }

    /// <summary>Removes our hooks, whichever folder they point at, and nothing else.</summary>
    /// <returns>True if the previous settings were backed up, which they aren't if nothing changed</returns>
    /// <exception cref="InvalidOperationException">The settings file can't be read as JSON.</exception>
    public bool Uninstall()
    {
        var root = ReadSettings();
        if (root["hooks"] is not JsonObject hooks) return false;

        bool changed = false;
        foreach (var evt in Events)
        {
            if (hooks[evt] is not JsonArray groups || !RemoveOurs(groups)) continue;

            changed = true;
            if (groups.Count == 0) hooks.Remove(evt);
        }

        if (!changed) return false;

        if (hooks.Count == 0) root.Remove("hooks");
        return WriteSettings(root);
    }

    /// <summary>
    /// Reads the settings file. Only a missing or blank file counts as empty. Anything
    /// else we can't read has to stop here, or writing would replace the user's settings.
    /// </summary>
    private JsonObject ReadSettings()
    {
        if (!File.Exists(SettingsPath)) return new JsonObject();

        var text = File.ReadAllText(SettingsPath);
        if (string.IsNullOrWhiteSpace(text)) return new JsonObject();

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"{SettingsPath} isn't valid JSON, so it hasn't been changed.\n\n{ex.Message}", ex);
        }

        return root as JsonObject
            ?? throw new InvalidOperationException(
                $"{SettingsPath} isn't a JSON object, so it hasn't been changed.");
    }

    private bool WriteSettings(JsonObject root)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        bool exists = File.Exists(SettingsPath);
        if (exists) File.Copy(SettingsPath, SettingsPath + ".bak", overwrite: true);

        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(SettingsPath, json);
        return exists;
    }

    private T GetOrAdd<T>(JsonObject parent, string name, T empty) where T : JsonNode
    {
        if (parent[name] is T existing) return existing;

        if (parent[name] is not null)
        {
            throw new InvalidOperationException(
                $"\"{name}\" in {SettingsPath} isn't in the expected format, so the file hasn't been changed.");
        }

        parent[name] = empty;
        return empty;
    }

    /// <summary>Takes our commands out of an event's groups, dropping any group that leaves empty.</summary>
    /// <param name="groups">The event's hook groups</param>
    /// <returns>True if anything was removed</returns>
    private static bool RemoveOurs(JsonArray groups)
    {
        bool removed = false;
        for (int i = groups.Count - 1; i >= 0; i--)
        {
            if ((groups[i] as JsonObject)?["hooks"] is not JsonArray inner) continue;

            int before = inner.Count;
            for (int j = inner.Count - 1; j >= 0; j--)
            {
                if (OurCommand(inner[j]) is not null) inner.RemoveAt(j);
            }

            if (inner.Count == before) continue;

            removed = true;
            if (inner.Count == 0) groups.RemoveAt(i);
        }

        return removed;
    }

    private static IEnumerable<string> OurCommands(JsonArray? groups)
        => (groups ?? new JsonArray())
            .OfType<JsonObject>()
            .SelectMany(g => g["hooks"] as JsonArray ?? new JsonArray())
            .Select(OurCommand)
            .OfType<string>();

    /// <summary>
    /// Recognises a command we installed, from any folder. It has to be exactly what we
    /// write, a quoted full path to the sink, so a user's own script that calls the sink
    /// is left alone.
    /// </summary>
    /// <param name="hook">An entry from a group's hook list</param>
    /// <returns>The command, or null if it isn't ours</returns>
    private static string? OurCommand(JsonNode? hook)
    {
        if ((hook as JsonObject)?["command"] is not JsonValue value
            || !value.TryGetValue<string>(out var command)
            || command.Length < 2 || command[0] != '"' || command[^1] != '"')
        {
            return null;
        }

        var path = command[1..^1];
        return !path.Contains('"')
            && Path.IsPathFullyQualified(path)
            && Path.GetFileName(path).Equals(SinkExeName, StringComparison.OrdinalIgnoreCase)
                ? command
                : null;
    }

    private bool IsCurrent(string command) => command.Equals(Command, StringComparison.OrdinalIgnoreCase);

    private static string? ResolveSinkExe()
    {
        var candidates = new[]
        {
            // 1. Next to the tray exe (post-build copy / published layout).
            Path.Combine(AppContext.BaseDirectory, SinkExeName),
            // 2. Sibling project build output (running from a dev tree).
            Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory,
                "..", "..", "..", "..",
                "AgentMonitor.HookSink", "bin",
#if DEBUG
                "Debug",
#else
                "Release",
#endif
                "net10.0", SinkExeName)),
        };

        return candidates.FirstOrDefault(File.Exists);
    }
}
