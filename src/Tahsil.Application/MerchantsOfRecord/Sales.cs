using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tahsil.Application.Catalog;
using Tahsil.Application.Common;
using Tahsil.Application.Invoices;
using Tahsil.Application.Subscriptions;
using Tahsil.Domain.Checkout;
using Tahsil.Domain.Money;
using Tahsil.Domain.Subscriptions;
using Tahsil.Providers.Abstractions;
using ModelPriceType = Tahsil.Domain.Catalog.PriceType;

namespace Tahsil.Application.MerchantsOfRecord;

/// <summary>Describes Tahsil's prices to a merchant of record, which sells, prices and bills them itself (ADP-21).</summary>
public sealed class Sales(ITahsilDbContext context, SubscriptionLines lines, IOptions<BillingOptions> billing)
{
    /// <summary>What a checkout session offers.</summary>
    public async Task<Sale> OfAsync(CheckoutSession session, string locale, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var items = await lines.PricedAsync(session.Items.Select(item => (item.PriceId, item.Quantity)), cancellationToken);
        return new Sale(await LinesAsync(items, locale, cancellationToken), TrialDays(session, items, now));
    }

    public async Task<IReadOnlyList<SaleLine>> LinesAsync(IReadOnlyList<SubscriptionItemSpec> items, string locale, CancellationToken cancellationToken)
    {
        var rateIds = items.Where(item => item.Price.TaxRateId is not null).Select(item => item.Price.TaxRateId!.Value).Distinct().ToList();
        var inclusive = await context.TaxRates.AsNoTracking().Where(rate => rateIds.Contains(rate.Id)).ToDictionaryAsync(rate => rate.Id, rate => rate.IsInclusive, cancellationToken);
        return [.. items.Select(item => Line(item, locale, inclusive))];
    }

    private static SaleLine Line(SubscriptionItemSpec item, string locale, Dictionary<Guid, bool> inclusive)
    {
        var (price, product, itemQuantity) = item;
        var quantity = itemQuantity ?? 1;
        var amount = PriceAmounts.For(price, quantity);
        var interval = price.Interval is { } unit ? new SaleInterval(unit.Map<SaleIntervalUnit>(), (int)price.IntervalCount!.Value) : null;
        return new SaleLine
        {
            PriceId = price.Id,
            PriceKey = price.Key,
            PriceName = price.Name ?? (interval is null ? product.Name : PriceDisplay.Recurrence(price.Interval!.Value.Map<Contracts.PriceInterval>(), interval.Count, locale)),
            ProductName = product.Name,
            ProductDescription = product.Description,
            ProductMetadata = product.Metadata,
            Quantity = quantity,
            // Tiers and decimal prices may not divide into whole amounts per unit; the adapter then sells the line as one.
            UnitAmount = InvoiceLines.UnitAmountOf(price) is { } each && each == decimal.Truncate(each) && each * quantity == amount ? (long)each : null,
            Amount = amount,
            Tax = price.TaxRateId is not { } rateId ? TaxBehavior.Unspecified : inclusive[rateId] ? TaxBehavior.Inclusive : TaxBehavior.Exclusive,
            Interval = interval,
        };
    }

    /// <summary>The trial in whole days, as merchants of record count it; an end the application gave is never brought forward.</summary>
    private int? TrialDays(CheckoutSession session, List<SubscriptionItemSpec> items, DateTimeOffset now)
    {
        if (session.Subscription is not { } terms)
        {
            return null;
        }

        var recurring = items.Where(item => item.Price.Type == ModelPriceType.Recurring).Select(item => item.Price);
        if (SubscriptionTrial.Resolve(terms.TrialEnd, terms.TrialDays, recurring, billing.Value.Zone, now) is not { } end)
        {
            return null;
        }

        var days = (end - now).TotalDays;
        return Math.Max(1, (int)(terms.TrialEnd is null ? Math.Round(days) : Math.Ceiling(days)));
    }
}
