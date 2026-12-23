using System.Globalization;

namespace RadioMixer.Models;

internal static class VolumeScale
{
    public const int MaxStep = 109;
    public const double AudibleThreshold = 0.0005;
    public const double SubOneUpperBound = 0.0095;

    public static double Sanitize(double value, double fallback = 0.5) =>
        double.IsFinite(value) ? Math.Clamp(value, 0, 1) + 0.0 : fallback;

    public static bool IsSubOnePercent(double value)
    {
        double v = Sanitize(value, 0);
        return v >= AudibleThreshold && v < SubOneUpperBound;
    }

    public static int ToStep(double value)
    {
        double pct = Sanitize(value, 0) * 100.0;
        if (pct < 0.95)
            return Math.Clamp((int)Math.Round(pct * 10.0, MidpointRounding.AwayFromZero), 0, 9);
        return Math.Clamp((int)Math.Round(pct, MidpointRounding.AwayFromZero), 1, 100) + 9;
    }

    public static double FromStep(int step)
    {
        step = Math.Clamp(step, 0, MaxStep);
        return step < 10 ? step / 1000.0 : (step - 9) / 100.0;
    }

    public static double Step(double current, int delta) => FromStep(ToStep(current) + delta);

    public static double FromPercent(double percent)
    {
        if (!double.IsFinite(percent)) return 0;
        double clamped = Math.Clamp(percent, 0, 100);
        if (clamped < 0.95)
            return Math.Clamp(Math.Round(clamped * 10.0, MidpointRounding.AwayFromZero), 0, 9) / 1000.0;
        return Math.Clamp(Math.Round(clamped, MidpointRounding.AwayFromZero), 1, 100) / 100.0;
    }

    public static double Quantize(double value) => FromStep(ToStep(value));

    public static string FormatPercent(double value, CultureInfo culture)
    {
        double v = Sanitize(value, 0);
        if (v < AudibleThreshold) return "0%";
        if (v < SubOneUpperBound)
            return Math.Round(v * 100.0, 1, MidpointRounding.AwayFromZero).ToString("0.0", culture) + "%";
        return Math.Round(v * 100.0, MidpointRounding.AwayFromZero).ToString("0", culture) + "%";
    }

    public static string FormatTooltip(double value, string template, CultureInfo culture)
    {
        double v = Sanitize(value, 0);
        string fmt = IsSubOnePercent(v)
            ? template.Replace("{0:P0}", "{0:P1}", StringComparison.Ordinal)
            : template;
        return string.Format(culture, fmt, v);
    }
}
