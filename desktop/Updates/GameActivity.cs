using System.Diagnostics;

namespace RadioMixer.Updates;

internal static class GameActivity
{
    internal static bool IsRunning()
    {
        foreach (var name in new[] { "larp", "vodka", "tequila", "darner", "game_scarlett_master", "victory", "xcl",
            "foxhound", "kelvaroq" })
        {
            var matches = Process.GetProcessesByName(name);
            foreach (var process in matches) process.Dispose();
            if (matches.Length > 0) return true;
        }
        return false;
    }
}
