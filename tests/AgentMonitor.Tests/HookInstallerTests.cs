using System.Text.Json.Nodes;
using AgentMonitor.Tray;
using Xunit;

public class HookInstallerTests : IDisposable
{
    private readonly string _root;
    private readonly string _settings;

    public HookInstallerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "amii-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
        _settings = Path.Combine(_root, "settings.json");
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", _root);

        // A stub sink next to the test assembly so the installer resolves a command.
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "AgentMonitor.HookSink.exe"), "stub");

        // Seed an existing, unrelated setting and Stop hook to prove preservation.
        File.WriteAllText(_settings,
            "{\"model\":\"opus\",\"hooks\":{\"Stop\":[{\"hooks\":[{\"type\":\"command\",\"command\":\"echo existing\"}]}]}}");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", null);
        try { Directory.Delete(_root, true); } catch { }
    }

    private JsonObject Read() => (JsonObject)JsonNode.Parse(File.ReadAllText(_settings))!;

    private static bool Has(JsonObject root, string evt, string contains)
        => (root["hooks"]?[evt] as JsonArray)?
            .SelectMany(g => (g?["hooks"] as JsonArray) ?? new JsonArray())
            .Any(h => (h?["command"]?.GetValue<string>() ?? "").Contains(contains)) ?? false;

    [Fact]
    public void Install_merges_without_clobbering()
    {
        var installer = new HookInstaller();
        Assert.True(installer.CanInstall);
        Assert.Equal(HookInstallState.NotInstalled, installer.GetState());

        installer.Install();
        var settings = Read();

        Assert.Equal(HookInstallState.Installed, installer.GetState());
        Assert.True(Has(settings, "UserPromptSubmit", "AgentMonitor.HookSink"));
        Assert.True(Has(settings, "Notification", "AgentMonitor.HookSink"));
        Assert.True(Has(settings, "SessionEnd", "AgentMonitor.HookSink"));
        Assert.True(Has(settings, "Stop", "echo existing"));       // preserved
        Assert.Equal("opus", settings["model"]?.GetValue<string>()); // preserved
        Assert.True(File.Exists(_settings + ".bak"));
    }

    [Fact]
    public void Backup_is_only_claimed_when_there_was_one()
    {
        var installer = new HookInstaller();
        Assert.False(installer.Uninstall()); // nothing of ours to remove

        File.Delete(_settings);
        Assert.False(installer.Install());
        Assert.False(File.Exists(_settings + ".bak"));

        Assert.True(installer.Uninstall());
        Assert.True(File.Exists(_settings + ".bak"));
    }

    [Fact]
    public void Install_is_idempotent()
    {
        var installer = new HookInstaller();
        installer.Install();
        int before = ((JsonArray)Read()["hooks"]!["Stop"]!).Count;

        installer.Install();
        Assert.Equal(before, ((JsonArray)Read()["hooks"]!["Stop"]!).Count);
    }

    [Fact]
    public void Uninstall_removes_only_ours()
    {
        var installer = new HookInstaller();
        installer.Install();
        installer.Uninstall();
        var settings = Read();

        Assert.Equal(HookInstallState.NotInstalled, installer.GetState());
        Assert.False(Has(settings, "UserPromptSubmit", "AgentMonitor.HookSink"));
        Assert.True(Has(settings, "Stop", "echo existing"));
        Assert.Equal("opus", settings["model"]?.GetValue<string>());
    }

    [Theory]
    [InlineData("""{"model":"opus",}""")]                  // trailing comma
    [InlineData("{\n// a comment\n\"model\":\"opus\"}")]
    [InlineData("""["not", "an object"]""")]
    [InlineData("""{"model":"opus","hooks":"unexpected"}""")]
    [InlineData("""{"model":"opus","hooks":{"Stop":{"unexpected":true}}}""")]
    public void Install_refuses_settings_it_cannot_safely_change(string content)
    {
        File.WriteAllText(_settings, content);
        File.WriteAllText(_settings + ".bak", "earlier backup");

        var ex = Assert.Throws<InvalidOperationException>(() => new HookInstaller().Install());

        Assert.Contains(_settings, ex.Message);
        Assert.Equal(content, File.ReadAllText(_settings));
        Assert.Equal("earlier backup", File.ReadAllText(_settings + ".bak"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Install_creates_settings_when_missing_or_blank(string? content)
    {
        File.Delete(_settings);
        if (content is not null) File.WriteAllText(_settings, content);

        var installer = new HookInstaller();
        installer.Install();

        Assert.Equal(HookInstallState.Installed, installer.GetState());
    }

    [Fact]
    public void Install_replaces_hooks_left_by_a_copy_in_another_folder()
    {
        WriteStopCommands(OldSink);
        var installer = new HookInstaller();
        Assert.Equal(HookInstallState.NeedsReinstall, installer.GetState());

        installer.Install();

        Assert.Equal(HookInstallState.Installed, installer.GetState());
        Assert.Equal(new[] { installer.Command }, StopCommands());
    }

    [Fact]
    public void Uninstall_keeps_other_commands_in_the_same_group()
    {
        // The last one is a user's own command that happens to run the sink.
        var wrapper = $"echo done && {OldSink}";
        var installer = new HookInstaller();
        WriteStopCommands("echo first", installer.Command!, OldSink, wrapper);

        installer.Uninstall();

        Assert.Equal(new[] { "echo first", wrapper }, StopCommands());
        Assert.Equal(HookInstallState.NotInstalled, installer.GetState());
    }

    [Fact]
    public void Uninstall_leaves_the_file_alone_when_there_is_nothing_of_ours()
    {
        var before = File.ReadAllText(_settings);

        new HookInstaller().Uninstall();

        Assert.Equal(before, File.ReadAllText(_settings));
        Assert.False(File.Exists(_settings + ".bak"));
    }

    private const string OldSink = @"""C:\Old Folder\AgentMonitor.HookSink.exe""";

    private void WriteStopCommands(params string[] commands)
    {
        var inner = new JsonArray(commands
            .Select(c => (JsonNode)new JsonObject { ["type"] = "command", ["command"] = c })
            .ToArray());
        var root = new JsonObject
        {
            ["hooks"] = new JsonObject { ["Stop"] = new JsonArray(new JsonObject { ["hooks"] = inner }) },
        };
        File.WriteAllText(_settings, root.ToJsonString());
    }

    private string?[] StopCommands()
        => ((JsonArray)Read()["hooks"]!["Stop"]!)
            .SelectMany(g => (JsonArray)g!["hooks"]!)
            .Select(h => h!["command"]?.GetValue<string>())
            .ToArray();
}
