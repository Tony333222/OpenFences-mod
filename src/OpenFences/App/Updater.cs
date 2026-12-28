namespace OpenFences.App;

/// <summary>The running version of OpenFences, read from the assembly's informational version.</summary>
internal static class Updater
{
    /// <summary>Running version. OPENFENCES_VERSION_OVERRIDE lets tests pretend to be older.</summary>
    public static Version Current
    {
        get
        {
            var o = Environment.GetEnvironmentVariable("OPENFENCES_VERSION_OVERRIDE");
            if (o is not null && Version.TryParse(o, out var ov)) return ov;
            string info = typeof(Updater).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                is [System.Reflection.AssemblyInformationalVersionAttribute a, ..] ? a.InformationalVersion : "0.0.0";
            return ParseVersion(info) ?? new Version(0, 0, 0);
        }
    }

    /// <summary>"v1.2.3", "1.2.3-beta+abc" → 1.2.3. Returns null for anything else.</summary>
    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var core = text.Trim().TrimStart('v', 'V').Split('+', '-')[0];
        return Version.TryParse(core, out var v) ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : null;
    }
}