using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace AgentMonitor.Tests;

/// <summary>
/// Runs the tests in the neutral language, so they get the English strings they compare
/// against whatever language the machine's set to.
/// </summary>
internal static class TestCulture
{
    /// <summary>Sets the UI culture before any test runs, on every thread that doesn't set its own.</summary>
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255", Justification = "xunit 2 has no assembly-wide setup, and this has to come before every test.")]
    internal static void UseNeutralLanguage()
    {
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
    }
}
