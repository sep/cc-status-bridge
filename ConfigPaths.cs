namespace ClaudeStatusBridge;

/// <summary>
/// Where the bridge's user configuration lives:
/// ~/.llm-status-bridge/appsettings.json. Historically the file sat next to
/// the binary, which tied settings to the install location (and lost them on
/// reinstall); MigrateLegacyFile() copies an existing legacy file here the
/// first time a build with this class runs.
/// </summary>
internal static class ConfigPaths
{
    public static string Dir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                     ".llm-status-bridge");

    public static string AppSettings => Path.Combine(Dir, "appsettings.json");

    /// <summary>Legacy location: appsettings.json next to the binary.</summary>
    public static string LegacyAppSettings =>
        Path.Combine(Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? AppContext.BaseDirectory,
                     "appsettings.json");

    public static void MigrateLegacyFile()
    {
        try
        {
            if (File.Exists(AppSettings) || !File.Exists(LegacyAppSettings)) return;
            Directory.CreateDirectory(Dir);
            File.Copy(LegacyAppSettings, AppSettings);
            // The old file is left in place on purpose: a rollback to an
            // older binary still finds its settings there, and in this build
            // the new location wins (it's added later in the config chain).
        }
        catch
        {
            // Best effort — the config builder treats both files as optional.
        }
    }
}
