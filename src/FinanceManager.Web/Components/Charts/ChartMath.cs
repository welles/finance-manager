using System.Globalization;
using FinanceManager.Web.Components.Shared;

namespace FinanceManager.Web.Components.Charts;

internal static class ChartMath
{
    /// <summary>About <paramref name="count"/> round tick values (1, 2, 2.5, 5 × 10ⁿ) covering min to max.</summary>
    public static List<decimal> Ticks(decimal min, decimal max, int count = 4)
    {
        if (max <= min) max = min + 1;
        var raw = (double)(max - min) / count;
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        // Whole euros at least: the labels show no cents (a flat balance would read 1.200, 1.200, 1.201, ...).
        var step = Math.Max(1m, (decimal)new[] { 1, 2, 2.5, 5, 10 }.Select(f => f * magnitude).First(s => s >= raw));
        var first = Math.Floor(min / step) * step;
        var ticks = new List<decimal>();
        for (var t = first; t < max + step; t += step)
        {
            ticks.Add(t);
            if (t >= max) break;
        }
        return ticks;
    }

    /// <summary>Position from the top in percent for a value between <paramref name="lo"/> and <paramref name="hi"/>.</summary>
    public static string Top(decimal value, decimal lo, decimal hi) => Pct(hi == lo ? 50 : (hi - value) / (hi - lo) * 100);

    /// <summary>CSS left for a fraction (0..1) of the plot area right of the axis labels.</summary>
    public static string Along(decimal fraction) =>
        $"calc(var(--gutter) + (100% - var(--gutter)) * {fraction.ToString("0.#####", CultureInfo.InvariantCulture)})";

    public static string Pct(decimal value) => value.ToString("0.###", CultureInfo.InvariantCulture) + "%";

    public static string Num(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>Axis label: whole euros.</summary>
    public static string Tick(decimal value) => value.ToString("#,##0", Format.German) + " €";
}
