using Microsoft.Win32;

namespace Soda.AssetQuickRead;

// The launcher's product ID identifies the installation, not a player's server.
// Never use directory names, language, user IDs or relative paths as evidence.
internal static class ClientEdition
{
    private static string? LocalPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1024) return null;
        var path = value.Trim().Replace('/', '\\');
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    internal static string Match(string? directory, IEnumerable<(string Biz, string Path)> installs)
    {
        var selected = LocalPath(directory);
        if (selected is null) return "unknown";
        var edition = "unknown";
        foreach (var (biz, path) in installs)
        {
            if (!string.Equals(selected, LocalPath(path), StringComparison.OrdinalIgnoreCase)) continue;
            var found = biz switch { "nap_cn" => "cn", "nap_global" => "global", _ => "unknown" };
            if (found == "unknown") continue;
            if (edition != "unknown" && edition != found) return "unknown";
            edition = found;
        }
        return edition;
    }

    internal static string Identify(string? directory)
    {
        if (!OperatingSystem.IsWindows() || LocalPath(directory) is null) return "unknown";
        try
        {
            var installs = new List<(string, string)>();
            foreach (var vendor in new[] { "miHoYo", "Cognosphere" })
            {
                using var hyp = Registry.CurrentUser.OpenSubKey($@"Software\{vendor}\HYP");
                if (hyp is null) continue;
                foreach (var channel in hyp.GetSubKeyNames())
                foreach (var biz in new[] { "nap_cn", "nap_global" })
                {
                    using var game = hyp.OpenSubKey($@"{channel}\{biz}");
                    if (game?.GetValue("GameBiz") is string id && id == biz &&
                        game.GetValue("GameInstallPath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string path)
                        installs.Add((id, path));
                }
            }
            return Match(directory, installs);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return "unknown";
        }
    }
}
