using System.Diagnostics;

namespace RadioMixer.Updates;

internal static class GameActivity
{
    internal static bool IsRunning()
    {
        foreach (var name in new[] { "larp", "larp-znver5", "larp-alderlake", "native-vi", "vodka", "vodka-avx1", "vodka-continued", "tequila", "tequila-native", "darner", "game_scarlett_master", "victory",
            "victory-suspect", "suspect", "xcl", "foxhound", "kelvaroq", "coroq-engine" })
        {
            var matches = Process.GetProcessesByName(name);
            foreach (var process in matches) process.Dispose();
            if (matches.Length > 0) return true;
        }
        return false;
    }
}
