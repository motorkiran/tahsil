using System.Text.Json;
using System.Text.Json.Nodes;
using Tahsil.Providers.Abstractions;

namespace Tahsil.Providers.Paddle;

/// <summary>The subscriptions Paddle runs (PDL-18): reading, canceling and changing them, and what a change would cost.</summary>
public sealed partial class PaddleProvider
{
    private const string BelowMinimum = "subscription_update_transaction_balance_less_than_charge_limit";

    public async Task<ManagedResult<ManagedSubscription>> GetSubscriptionAsync(ProviderContext context, string subscription, CancellationToken cancellationToken) =>
        Read(await PaddleApi.GetAsync(context, $"/subscriptions/{subscription}", cancellationToken), change: false);

    /// <summary>
    /// The transactions that changed since an instant, such as an old one that was paid at last, and all refunds:
    /// Paddle's adjustments cannot be listed by time.
    /// </summary>
    public async Task<ManagedResult<ManagedHistory>> GetHistoryAsync(ProviderContext context, string subscription, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var (transactions, failure) = await PaddleApi.ListAsync(
            context, $"/transactions?subscription_id={subscription}&{Since("updated_at", since)}&order_by=created_at%5BASC%5D&per_page=30", cancellationToken);
        if (failure is not null)
        {
            return PaddleFailures.Refused<ManagedHistory>(failure, change: false);
        }

        (var adjustments, failure) = await AdjustmentsAsync(context, $"subscription_id={subscription}", cancellationToken);
        return failure is not null
            ? PaddleFailures.Refused<ManagedHistory>(failure, change: false)
            : ManagedResult.Ok(new ManagedHistory(
                [.. transactions.Select(PaddleReader.Transaction).OfType<ManagedTransaction>()],
                [.. adjustments.OrderBy(adjustment => adjustment.DateTimeAt("created_at")).Select(PaddleReader.Refund).OfType<ManagedRefund>()]));
    }

    public async Task<ManagedResult<ManagedSubscription>> CancelAsync(ProviderContext context, string subscription, bool atPeriodEnd, CancellationToken cancellationToken) =>
        Read(
            await PaddleApi.PostAsync(
                context, $"/subscriptions/{subscription}/cancel", new JsonObject { ["effective_from"] = atPeriodEnd ? "next_billing_period" : "immediately" }, cancellationToken),
            change: true);

    public async Task<ManagedResult<ManagedSubscription>> KeepAsync(ProviderContext context, string subscription, CancellationToken cancellationToken) =>
        Read(await PaddleApi.PatchAsync(context, $"/subscriptions/{subscription}", new JsonObject { ["scheduled_change"] = null }, cancellationToken), change: true);

    public async Task<ManagedResult<ManagedPreview>> PreviewChangeAsync(ProviderContext context, ManagedChange change, CancellationToken cancellationToken)
    {
        var answer = await SendChangeAsync(context, change, "/preview", cancellationToken);
        return answer.IsOk ? ManagedResult.Ok(Preview(context, answer.Value.Data)) : answer.As<ManagedPreview>();
    }

    public async Task<ManagedResult<ManagedPreview>> PreviewRenewalAsync(ProviderContext context, string subscription, CancellationToken cancellationToken)
    {
        var answer = await PaddleApi.GetAsync(context, $"/subscriptions/{subscription}?include=next_transaction", cancellationToken);
        return answer.Succeeded ? ManagedResult.Ok(Preview(context, answer.Data)) : PaddleFailures.Refused<ManagedPreview>(answer, change: false);
    }

    public async Task<ManagedResult<ManagedSubscription>> ChangeAsync(ProviderContext context, ManagedChange change, CancellationToken cancellationToken)
    {
        var answer = await SendChangeAsync(context, change, string.Empty, cancellationToken);
        return answer.IsOk ? Read(answer.Value, change: true) : answer.As<ManagedSubscription>();
    }

    public async Task<ManagedResult<ManagedSubscription>> ChangeTrialEndAsync(ProviderContext context, string subscription, DateTimeOffset? endsAt, CancellationToken cancellationToken) => Read(
        endsAt is { } at
            ? await PaddleApi.PatchAsync(
                context,
                $"/subscriptions/{subscription}",
                new JsonObject { ["next_billed_at"] = at.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture), ["proration_billing_mode"] = "do_not_bill" },
                cancellationToken)
            : await PaddleApi.PostAsync(context, $"/subscriptions/{subscription}/activate", null, cancellationToken, PaddleApi.ChargeTimeout),
        change: true);

    /// <summary>A transaction of zero for the new card, or the overdue one, opened like a checkout.</summary>
    public async Task<ManagedResult<Presentation>> StartCardUpdateAsync(ProviderContext context, string subscription, Uri returnUrl, string locale, CancellationToken cancellationToken)
    {
        var answer = await PaddleApi.GetAsync(context, $"/subscriptions/{subscription}/update-payment-method-transaction", cancellationToken);
        return answer.Succeeded && answer.Data.TextAt("id") is { } transaction
            ? ManagedResult.Ok<Presentation>(PaddleScripts.Checkout(context, transaction, returnUrl, locale))
            : PaddleFailures.Refused<Presentation>(answer, change: false);
    }

    public async Task<ManagedResult<Uri>> GetInvoiceDocumentAsync(ProviderContext context, string transaction, CancellationToken cancellationToken)
    {
        var answer = await PaddleApi.GetAsync(context, $"/transactions/{transaction}/invoice?disposition=inline", cancellationToken);
        return answer.Succeeded && Uri.TryCreate(answer.Data.TextAt("url"), UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps
            ? ManagedResult.Ok(url)
            : PaddleFailures.Refused<Uri>(answer, change: false);
    }

    public async Task<ManagedResult<string>> UpdateCustomerAsync(ProviderContext context, string providerCustomer, CustomerInfo customer, CancellationToken cancellationToken)
    {
        // Paddle's customer may have been there before this one, found by an email address that nobody has verified. Only
        // the one that was made for this customer is changed, or their receipts would go to somebody else.
        var known = await PaddleApi.GetAsync(context, $"/customers/{providerCustomer}", cancellationToken);
        if (!known.Succeeded)
        {
            return PaddleFailures.Refused<string>(known, change: false);
        }

        if (known.Data.TextAt("custom_data", CustomerData) != customer.Id.ToString())
        {
            return ManagedResult.Refused<string>(ManagedRefusal.Conflict, "customer_not_made_here", "Paddle had this customer before, so its email and name are not changed.");
        }

        var answer = await PaddleApi.PatchAsync(context, $"/customers/{providerCustomer}", new JsonObject { ["email"] = customer.Email, ["name"] = customer.Name }, cancellationToken);
        return answer.Succeeded ? ManagedResult.Ok(answer.Data.TextAt("id") ?? providerCustomer) : PaddleFailures.Refused<string>(answer, change: true);
    }

    public Presentation PaymentLinkPage(ProviderContext context, string locale) => PaddleScripts.PaymentLink(context, locale);

    public string PaymentLinkQuery(string transaction) => $"_ptxn={Uri.EscapeDataString(transaction)}";

    private static ManagedResult<ManagedSubscription> Read(PaddleAnswer answer, bool change) =>
        answer.Succeeded && PaddleReader.Subscription(answer.Data) is { } subscription
            ? ManagedResult.Ok(subscription)
            : PaddleFailures.Refused<ManagedSubscription>(answer, change);

    /// <summary>
    /// Sends a change of items, or asks what it would cost. A difference too small for Paddle to charge joins the next
    /// renewal instead, both in the preview and in the change.
    /// </summary>
    private static async Task<ManagedResult<PaddleAnswer>> SendChangeAsync(ProviderContext context, ManagedChange change, string suffix, CancellationToken cancellationToken)
    {
        if (PaddleItems.UnknownCategory(change.Lines) is { } problem)
        {
            return ManagedResult.Refused<PaddleAnswer>(ManagedRefusal.Other, "unknown_tax_category", problem);
        }

        var current = await PaddleApi.GetAsync(context, $"/subscriptions/{change.Subscription}", cancellationToken);
        if (!current.Succeeded)
        {
            return PaddleFailures.Refused<PaddleAnswer>(current, change: false);
        }

        var existing = current.Data.ArrayAt("items").ToList();
        var trialing = current.Data.TextAt("status") == "trialing";
        var sameInterval = existing.Count > 0 && change.Lines.All(line => existing[0].PropertyAt("price") is { } price && PaddleItems.HasInterval(price, line.Interval));
        if (!trialing && !sameInterval && change.Proration == ManagedProration.CreateProrations)
        {
            return ManagedResult.Refused<PaddleAnswer>(
                ManagedRefusal.Other, "interval_change", "A change of the billing interval starts a new period, so its difference cannot wait for the next renewal.");
        }

        var mode = trialing
            ? "do_not_bill"
            : change.Proration switch
            {
                ManagedProration.AlwaysInvoice => "prorated_immediately",
                ManagedProration.CreateProrations => "prorated_next_billing_period",
                _ => sameInterval ? "do_not_bill" : "full_immediately",
            };
        var answer = await SendAsync(mode);
        if (answer.Code == BelowMinimum && mode == "prorated_immediately" && sameInterval)
        {
            answer = await SendAsync("prorated_next_billing_period");
        }

        return answer.Succeeded ? ManagedResult.Ok(answer) : PaddleFailures.Refused<PaddleAnswer>(answer, change: suffix.Length == 0);

        Task<PaddleAnswer> SendAsync(string prorationMode) => PaddleApi.PatchAsync(
            context,
            $"/subscriptions/{change.Subscription}{suffix}",
            new JsonObject
            {
                ["items"] = Items(existing, change, Category(context)),
                ["proration_billing_mode"] = prorationMode,
                ["on_payment_failure"] = "prevent_change",
            },
            cancellationToken,
            PaddleApi.ChargeTimeout);
    }

    /// <summary>All items the subscription will have: what stays keeps its Paddle price, the rest gets a new one without a trial.</summary>
    private static JsonArray Items(List<JsonElement> existing, ManagedChange change, string category)
    {
        var items = new JsonArray();
        foreach (var line in change.Lines)
        {
            var same = existing.FirstOrDefault(item => PaddleItems.IsSame(item, line, change.Currency));
            items.Add(same.TextAtOrNull("price", "id") is { } price
                ? new JsonObject { ["price_id"] = price, ["quantity"] = same.Int64At("quantity") }
                : PaddleItems.Build(line, change.Currency, null, category));
        }

        return items;
    }

    private static ManagedPreview Preview(ProviderContext context, JsonElement data)
    {
        var now = context.Time.GetUtcNow();
        return new ManagedPreview
        {
            Immediate = PaddleReader.Preview(data, "immediate_transaction", ManagedTransactionReason.SubscriptionUpdate, now),
            Next = PaddleReader.Preview(data, "next_transaction", ManagedTransactionReason.SubscriptionCycle, now),
            Credit = data.TextAt("update_summary", "result", "action") == "credit" ? Math.Abs(data.Int64At("update_summary", "result", "amount") ?? 0) : 0,
            NextBilledAt = data.DateTimeAt("next_billed_at"),
        };
    }
}
