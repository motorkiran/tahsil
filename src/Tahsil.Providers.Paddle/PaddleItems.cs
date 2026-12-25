using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tahsil.Providers.Abstractions;

namespace Tahsil.Providers.Paddle;

/// <summary>
/// Tahsil's prices as Paddle's items (PDL-7 to PDL-9), and the comparison of what was sold with what was offered
/// (PDL-12). Nothing is kept in Paddle's catalog: every line carries its own price and product.
/// </summary>
internal static class PaddleItems
{
    public const string CategoryMetadata = "paddle_tax_category";

    /// <summary>The Tahsil price of a Paddle price.</summary>
    public const string PriceData = "tahsil_price";

    /// <summary>The real quantity of a line that Paddle sees as one unit, because its amount is not whole per unit.</summary>
    public const string QuantityData = "tahsil_quantity";

    public static readonly IReadOnlyList<string> Categories =
    [
        "saas", "standard", "digital-goods", "ebooks", "implementation-services", "professional-services", "software-programming-services", "training-services", "website-hosting",
    ];

    /// <summary>The first product with a tax category Paddle does not have, or nothing.</summary>
    public static string? UnknownCategory(IReadOnlyList<SaleLine> lines) =>
        lines.FirstOrDefault(line => line.ProductMetadata.TryGetValue(CategoryMetadata, out var category) && !Categories.Contains(category)) is { } line
            ? $"The product '{line.ProductName}' has the unknown Paddle tax category '{line.ProductMetadata[CategoryMetadata]}' in its {CategoryMetadata} metadata."
            : null;

    public static JsonObject Build(SaleLine line, string currency, int? trialDays, string defaultCategory)
    {
        var folded = line.UnitAmount is null;
        var quantity = folded ? 1 : line.Quantity;
        var custom = new JsonObject { [PriceData] = line.PriceId.ToString() };
        if (folded)
        {
            custom[QuantityData] = line.Quantity.ToString(CultureInfo.InvariantCulture);
        }

        return new JsonObject
        {
            ["quantity"] = quantity,
            ["price"] = new JsonObject
            {
                ["name"] = Limit(folded ? $"{line.PriceName} × {line.Quantity.ToString(CultureInfo.InvariantCulture)}" : line.PriceName, 150),
                ["description"] = Limit($"Tahsil price {line.PriceKey ?? line.PriceId.ToString()}", 500),
                ["unit_price"] = new JsonObject
                {
                    ["amount"] = (line.UnitAmount ?? line.Amount).ToString(CultureInfo.InvariantCulture),
                    ["currency_code"] = currency,
                },
                ["quantity"] = new JsonObject { ["minimum"] = quantity, ["maximum"] = quantity },
                ["billing_cycle"] = line.Interval is { } interval ? Interval(interval.Unit, interval.Count) : null,
                ["trial_period"] = line.Interval is not null && trialDays is { } days ? Trial(days) : null,
                ["tax_mode"] = line.Tax switch
                {
                    TaxBehavior.Inclusive => "internal",
                    TaxBehavior.Exclusive => "external",
                    _ => "account_setting",
                },
                ["custom_data"] = custom,
                ["product"] = new JsonObject
                {
                    ["name"] = Limit(line.ProductName, 200),
                    ["description"] = string.IsNullOrWhiteSpace(line.ProductDescription) ? null : Limit(line.ProductDescription, 2048),
                    ["tax_category"] = line.ProductMetadata.GetValueOrDefault(CategoryMetadata, defaultCategory),
                },
            },
        };
    }

    /// <summary>
    /// The items as one text that is the same for the same prices, quantities, amounts, intervals and trials in any
    /// order: kept with the payment, and compared with what the customer paid for.
    /// </summary>
    public static string Canonical(IEnumerable<JsonElement> items) => string.Join(
        ';',
        items.Select(item =>
        {
            var interval = item.TextAt("price", "billing_cycle", "interval");
            return string.Join(
                '|',
                item.TextAt("price", "custom_data", PriceData) ?? "unknown",
                item.TextAt("price", "custom_data", QuantityData) ?? "-",
                item.TextAt("quantity"),
                item.TextAt("price", "unit_price", "amount"),
                item.TextAt("price", "unit_price", "currency_code"),
                interval is null ? "once"
                    : $"{item.TextAt("price", "billing_cycle", "frequency")} {interval}{(item.PropertyAt("price", "trial_period") is null ? string.Empty : " after a trial")}");
        }).Order(StringComparer.Ordinal));

    public static string Canonical(JsonArray items)
    {
        using var document = JsonDocument.Parse(items.ToJsonString());
        return Canonical(document.RootElement.EnumerateArray());
    }

    /// <summary>The Tahsil price of a Paddle price; none when it was made in Paddle.</summary>
    public static Guid? PriceOf(JsonElement price) => Guid.TryParse(price.TextAt("custom_data", PriceData), out var id) ? id : null;

    /// <summary>The quantity in Tahsil's terms.</summary>
    public static int QuantityOf(JsonElement? price, long? quantity)
    {
        var units = price?.Int64At("custom_data", QuantityData) is { } folded and > 0 ? folded * (quantity ?? 1) : quantity ?? 1;
        return (int)Math.Clamp(units, 0, int.MaxValue);
    }

    /// <summary>Whether a line of a change is the item the subscription already has, so that Paddle keeps its price.</summary>
    public static bool IsSame(JsonElement item, SaleLine line, string currency) =>
        item.PropertyAt("price") is { } price && PriceOf(price) == line.PriceId
        && item.Int64At("quantity") == (line.UnitAmount is null ? 1 : line.Quantity)
        && QuantityOf(price, item.Int64At("quantity")) == line.Quantity
        && price.Int64At("unit_price", "amount") == (line.UnitAmount ?? line.Amount)
        && string.Equals(price.TextAt("unit_price", "currency_code"), currency, StringComparison.Ordinal)
        && HasInterval(price, line.Interval);

    public static bool HasInterval(JsonElement price, SaleInterval? interval) => interval is null
        ? price.PropertyAt("billing_cycle") is null
        : price.TextAt("billing_cycle", "interval") == Unit(interval.Unit) && price.Int64At("billing_cycle", "frequency") == interval.Count;

    private static JsonObject Interval(SaleIntervalUnit unit, int count) => new() { ["interval"] = Unit(unit), ["frequency"] = count };

    /// <summary>A card is always asked for at the start of a trial (CHK-34).</summary>
    private static JsonObject Trial(int days) => new() { ["interval"] = "day", ["frequency"] = days, ["requires_payment_method"] = true };

    private static string Unit(SaleIntervalUnit unit) => unit switch
    {
        SaleIntervalUnit.Day => "day",
        SaleIntervalUnit.Week => "week",
        SaleIntervalUnit.Month => "month",
        SaleIntervalUnit.Year => "year",
        _ => throw new ArgumentOutOfRangeException(nameof(unit)),
    };

    private static string Limit(string value, int length) => value.Length <= length ? value : string.Concat(value.AsSpan(0, length - 1), "…");
}
