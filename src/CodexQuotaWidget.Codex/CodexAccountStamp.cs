namespace CodexQuotaWidget.Codex;

// Cockpit replaces its projection when it applies a Codex account. File metadata
// is sufficient to invalidate a session, including switches while we were closed.
public readonly record struct CodexAccountStamp(long CockpitWriteUtc, long LoginWriteUtc)
{
    public const string CockpitMarker = ".cockpit_codex_auth.json";

    public static string Home =>
        Environment.GetEnvironmentVariable("CODEX_HOME") is { } home && !string.IsNullOrWhiteSpace(home)
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");

    public static CodexAccountStamp Read(string home) =>
        new(LastWrite(Path.Combine(home, CockpitMarker)), LastWrite(Path.Combine(home, "auth.json")));

    private static long LastWrite(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? file.LastWriteTimeUtc.Ticks : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
