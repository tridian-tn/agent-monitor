using System.Globalization;
using System.Reflection;
using System.Resources;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AgentMonitor.Core.Status;
using AgentMonitor.Providers.ClaudeCode;
using AgentMonitor.Providers.Codex;
using Xunit;

namespace AgentMonitor.Tests;

public class StringsTests
{
    private static readonly string Src = Path.Combine(FindRepoRoot(), "src");

    public static TheoryData<string> Projects => new()
    {
        "AgentMonitor.Core",
        "AgentMonitor.Providers.ClaudeCode",
        "AgentMonitor.Providers.Codex",
        "AgentMonitor.Tray",
    };

    /// <summary>
    /// Every string in a project's Strings.resx can be read back from its built assembly,
    /// under the name the generated Strings class asks for.
    /// </summary>
    [Theory]
    [MemberData(nameof(Projects))]
    public void EveryStringLoadsFromItsAssembly(string project)
    {
        var resources = new ResourceManager($"{project}.Strings", LoadAssembly(project));

        foreach (var (name, value) in ReadResx(Path.Combine(Src, project, "Strings.resx")))
        {
            Assert.Equal(value, resources.GetString(name, CultureInfo.InvariantCulture));
        }
    }

    /// <summary>US English spells grey the American way, and other English keeps the British default.</summary>
    [Theory]
    [InlineData("en-US", "Gray")]
    [InlineData("en-GB", "Grey")]
    [InlineData("en-AU", "Grey")]
    [InlineData("en", "Grey")]
    public void GreyIsSpeltForTheCulture(string culture, string expected)
    {
        var resources = new ResourceManager("AgentMonitor.Tray.Strings", LoadAssembly("AgentMonitor.Tray"));

        Assert.Equal(expected, resources.GetString("ColorGrey", new CultureInfo(culture)));
    }

    /// <summary>A string the US translation doesn't have comes from the British English.</summary>
    [Fact]
    public void UsEnglishFallsBackToBritish()
    {
        var resources = new ResourceManager("AgentMonitor.Tray.Strings", LoadAssembly("AgentMonitor.Tray"));

        Assert.Equal("Exit", resources.GetString("MenuExit", new CultureInfo("en-US")));
    }

    /// <summary>The English strings that take values are valid format strings.</summary>
    [Theory]
    [MemberData(nameof(Projects))]
    public void EnglishFormatStringsFormat(string project)
    {
        foreach (var (name, value) in ReadResx(Path.Combine(Src, project, "Strings.resx")))
        {
            var placeholders = Placeholders(value);
            if (placeholders.Count == 0) continue;

            var ex = Record.Exception(() => Format(value, placeholders.Max() + 1));
            Assert.True(ex is null, $"{project} {name}: {ex?.Message}");
        }
    }

    /// <summary>
    /// A translation takes the same values as the English, so a mistake in one can't
    /// throw when the menu opens.
    /// </summary>
    [Fact]
    public void TranslationsUseTheSamePlaceholders()
    {
        var problems = new List<string>();

        foreach (var neutralPath in Directory.EnumerateFiles(Src, "Strings.resx", SearchOption.AllDirectories))
        {
            var neutral = ReadResx(neutralPath).ToDictionary(e => e.Name, e => e.Value);
            var folder = Path.GetDirectoryName(neutralPath)!;

            foreach (var path in Directory.EnumerateFiles(folder, "Strings.*.resx"))
            {
                var file = Path.GetRelativePath(Src, path);
                foreach (var (name, value) in ReadResx(path))
                {
                    if (!neutral.TryGetValue(name, out var english))
                    {
                        problems.Add($"{file} {name}: not in the English");
                        continue;
                    }

                    var expected = Placeholders(english);
                    var actual = Placeholders(value);
                    if (!expected.SetEquals(actual))
                    {
                        problems.Add($"{file} {name}: has {Describe(actual)}, but the English has {Describe(expected)}");
                    }
                    else if (expected.Count > 0 && Record.Exception(() => Format(value, expected.Max() + 1)) is { } ex)
                    {
                        problems.Add($"{file} {name}: {ex.Message}");
                    }
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    private static Assembly LoadAssembly(string project) => project switch
    {
        "AgentMonitor.Core" => typeof(StatusAggregator).Assembly,
        "AgentMonitor.Providers.ClaudeCode" => typeof(ClaudeCodeProvider).Assembly,
        "AgentMonitor.Providers.Codex" => typeof(CodexProvider).Assembly,
        // The tests can't reference a Windows app, so the build puts its path here instead.
        "AgentMonitor.Tray" => Assembly.LoadFrom(typeof(StringsTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "TrayAssemblyPath").Value!),
        _ => throw new ArgumentOutOfRangeException(nameof(project), project, null),
    };

    private static IEnumerable<(string Name, string Value)> ReadResx(string path)
        => XDocument.Load(path).Root!.Elements("data")
            .Where(d => d.Attribute("type") is null)
            .Select(d => ((string)d.Attribute("name")!, (string?)d.Element("value") ?? ""));

    /// <summary>The numbers in a format string's placeholders, such as 0 and 1 in "{0} — {1}".</summary>
    /// <param name="value">The format string</param>
    /// <returns>The numbers, without repeats</returns>
    private static HashSet<int> Placeholders(string value)
        => Regex.Matches(value.Replace("{{", "").Replace("}}", ""), @"\{(\d+)[^{}]*\}")
            .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            .ToHashSet();

    private static string Format(string value, int count)
        => string.Format(CultureInfo.InvariantCulture, value, Enumerable.Repeat<object>("x", count).ToArray());

    private static string Describe(HashSet<int> placeholders)
        => placeholders.Count == 0 ? "no placeholders" : string.Join(", ", placeholders.Order().Select(p => $"{{{p}}}"));

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AgentMonitor.slnx"))) return dir.FullName;
        }

        throw new DirectoryNotFoundException($"No AgentMonitor.slnx above {AppContext.BaseDirectory}");
    }
}
