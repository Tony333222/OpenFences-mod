namespace OpenFences.App;

/// <summary>
/// Where OpenFences keeps its files. The log, icon cache and reports live in <see cref="DataDir"/>;
/// layout.json lives next to the exe (see <see cref="LayoutPath"/>). OPENFENCES_DATA_DIR redirects
/// everything so test and benchmark runs can never touch a real user's layout.
/// </summary>
public static class AppPaths
{
    private static readonly string? s_dataOverride = NonEmpty("OPENFENCES_DATA_DIR");
    private static readonly string? s_desktopOverride = NonEmpty("OPENFENCES_DESKTOP_DIR");

    public static string DataDir { get; } = s_dataOverride
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenFences");

    /// <summary>
    /// Sandbox: both OPENFENCES_DATA_DIR and OPENFENCES_DESKTOP_DIR are set. The app then treats
    /// OPENFENCES_DESKTOP_DIR as the Desktop folder and touches nothing outside the two folders (no
    /// Explorer view, registry, sign-in task or updates), so it can run beside a real instance.
    /// </summary>
    public static bool Sandbox { get; } = s_dataOverride is not null && s_desktopOverride is not null;

    /// <summary>The folder that plays the Desktop in <see cref="Sandbox"/> mode, else null.</summary>
    public static string? SandboxDesktop { get; } = s_dataOverride is not null && s_desktopOverride is not null
        ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(s_desktopOverride)) : null;

    public static string File(string name) => Path.Combine(DataDir, name);

    /// <summary>
    /// Where layout.json lives: next to the running exe by default, so the program and its layout
    /// travel together. OPENFENCES_DATA_DIR wins so tests, sandboxes and benchmarks never touch the
    /// real installation's layout. The icon cache and the log stay in <see cref="DataDir"/>.
    /// </summary>
    public static string LayoutPath { get; } = s_dataOverride is not null
        ? File("layout.json")
        : Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, "layout.json");

    /// <summary>An environment variable; an empty one counts as not set.</summary>
    internal static string? NonEmpty(string variable) =>
        Environment.GetEnvironmentVariable(variable) is { Length: > 0 } v ? v : null;
}
