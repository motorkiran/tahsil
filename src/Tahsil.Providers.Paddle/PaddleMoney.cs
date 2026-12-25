using Tahsil.Providers.Abstractions;

namespace Tahsil.Providers.Paddle;

/// <summary>The currencies Paddle charges in and the least it charges, in minor units (PDL-25).</summary>
internal static class PaddleMoney
{
    private static readonly HashSet<string> WithoutMinorUnit = new(StringComparer.Ordinal) { "JPY", "KRW", "CLP", "VND" };

    public static IReadOnlyDictionary<string, long> Minimums { get; } = new Dictionary<string, long>(StringComparer.Ordinal)
    {
        ["USD"] = 70,
        ["EUR"] = 65,
        ["GBP"] = 55,
        ["TRY"] = 27_00,
        ["AUD"] = 1_10,
        ["BRL"] = 4_00,
        ["CAD"] = 1_00,
        ["CHF"] = 60,
        ["CNY"] = 5_10,
        ["CZK"] = 15_50,
        ["DKK"] = 4_70,
        ["HKD"] = 5_50,
        ["HUF"] = 252_00,
        ["ILS"] = 2_50,
        ["INR"] = 60_00,
        ["MXN"] = 13_70,
        ["NOK"] = 7_25,
        ["NZD"] = 1_20,
        ["PEN"] = 2_50,
        ["PLN"] = 2_65,
        ["SEK"] = 6_80,
        ["SGD"] = 90,
        ["THB"] = 23_00,
        ["TWD"] = 25_00,
        ["UAH"] = 29_00,
        ["ZAR"] = 12_75,
        ["ARS"] = 780_00,
        ["COP"] = 2_980_00,
        ["JPY"] = 100,
        ["KRW"] = 980,
        ["CLP"] = 800,
        ["VND"] = 20_276,
    };

    public static int Exponent(string currency) => WithoutMinorUnit.Contains(currency) ? 0 : 2;

    public static Amount Amount(long minorUnits, string currency) => new(minorUnits, currency, Exponent(currency));
}
