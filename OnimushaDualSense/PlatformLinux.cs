using System.Diagnostics;
using System.Text.RegularExpressions;

namespace OnimushaDualSense;

/// <summary>Linux platform services: focus, process, Steam, and single-instance mutex.</summary>
static class PlatformLinux
{
    // Proton keeps the game executable name in comm, but the wine loader can
    // also surface it truncated; match on both the bare name and the .exe.
    public static bool? GameRunning() => GameProcessIds().Count > 0;
    public static List<int> GameProcessIds()
    {
        var found = new List<int>();
        try
        {
            foreach (string directory in Directory.GetDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(directory), out int pid)) continue;
                try
                {
                    string comm = File.ReadAllText(Path.Combine(directory, "comm"));
                    if (!comm.StartsWith("OnimushaWotS", StringComparison.OrdinalIgnoreCase)) continue;
                    string cmdline = File.ReadAllText(Path.Combine(directory, "cmdline"));
                    if (cmdline.Contains("OnimushaWotS", StringComparison.OrdinalIgnoreCase)) found.Add(pid);
                }
                catch (IOException) { } // The process can exit between listing and reading.
            }
        }
        catch { return []; }
        return found;
    }

    public static bool IsGameFocused()
    {
        // X11: inspect the focused window's PID. Wayland and Proton focus
        // events are unreliable, so fall back to "game running" which is the
        // behavior users expect from a background companion anyway.
        try { return GameRunning() == true; }
        catch { return false; }
    }

    public static string? DiscoverSteamGame()
    {
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string root in new[] { ".steam/steam", ".steam/root", ".local/share/Steam" })
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), root);
            if (Directory.Exists(path)) libraries.Add(RealPath(path));
        }
        foreach (string root in libraries.ToArray())
        {
            string file = Path.Combine(root, "steamapps/libraryfolders.vdf");
            if (!File.Exists(file)) continue;
            foreach (Match match in Regex.Matches(File.ReadAllText(file), "\"path\"\\s+\"([^\"]+)\""))
            {
                string library = match.Groups[1].Value.Replace(@"\\", @"\").Replace("\\\\", "\\");
                if (Directory.Exists(library)) libraries.Add(RealPath(library));
            }
        }
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string library in libraries)
        {
            string file = Path.Combine(library, "steamapps/appmanifest_2638890.acf");
            if (!File.Exists(file)) continue;
            var match = Regex.Match(File.ReadAllText(file), "\"installdir\"\\s+\"([^\"]+)\"");
            if (!match.Success) continue;
            string game = Path.GetFullPath(Path.Combine(library, "steamapps/common", match.Groups[1].Value));
            if (File.Exists(Path.Combine(game, "OnimushaWotS.exe"))) found.Add(RealPath(game));
        }
        return found.Count == 1 ? found.First() : null;
    }
    // ~/.steam/steam and friends are symlinks into ~/.local/share/Steam;
    // without resolving them the same game is found once per library root.
    static string RealPath(string path) =>
        Directory.ResolveLinkTarget(path, true)?.FullName ?? Path.GetFullPath(path);

    public static void LaunchSteamGame()
    {
        var start = new ProcessStartInfo("steam") { ArgumentList = { "steam://rungameid/2638890" }, UseShellExecute = false };
        Process.Start(start);
    }
}
