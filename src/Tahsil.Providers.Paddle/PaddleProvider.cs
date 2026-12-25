using System.Text.Json;
using System.Text.Json.Nodes;
using Tahsil.Providers.Abstractions;

namespace Tahsil.Providers.Paddle;

/// <summary>
/// Paddle (docs/specs/providers/paddle.md) as a merchant of record: customers buy in Paddle's own checkout, opened over
/// Tahsil's page; Paddle decides the tax, issues the invoice, renews the subscription, and tells Tahsil with signed
/// notifications that carry the whole object. This part has the payments and refunds.
/// </summary>
public sealed partial class PaddleProvider : IPaymentProvider, IMerchantOfRecord
{
    public const string Key = "paddle";

    internal const string ClientToken = "clientToken";

    private const string NotificationSecret = "notificationSecret";
    private const string TaxCategory = "taxCategory";
    private const string TransactionData = "transactionId";
    private const string ItemsData = "items";
    private const string PaymentData = "tahsil_payment";
    private const string CustomerData = "tahsil_customer";

    /// <summary>What Tahsil needs the key for (§1).</summary>
    private static readonly string[] Permissions = ["customer.write", "address.read", "transaction.write", "subscription.write", "adjustment.write"];

    /// <summary>How long a paid transaction may take to complete while the customer waits (PDL-11); shorter in tests.</summary>
    internal IReadOnlyList<TimeSpan> CompletionWaits { get; init; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)];

    public ProviderDescriptor Descriptor { get; } = new()
    {
        Key = Key,
        DisplayName = "Paddle",
        Credentials =
        [
            new FieldDefinition
            {
                Key = PaddleApi.ApiKey,
                Label = "API key",
                Type = FieldType.Secret,
                Pattern = "^pdl_(live|sdbx)_apikey_[a-z0-9]{26}_[a-zA-Z0-9]{22}_[a-zA-Z0-9]{3}$",
                Description = "With write access to customers, transactions, subscriptions and adjustments, read access to addresses, and nothing else.",
            },
            new FieldDefinition
            {
                Key = NotificationSecret,
                Label = "Notification secret key",
                Type = FieldType.Secret,
                Pattern = "^pdl_ntfset_[a-zA-Z0-9]{26}_[a-zA-Z0-9]{32}$",
                Description = "Of the notification destination for this connection's notification URL.",
            },
        ],
        Settings =
        [
            new FieldDefinition
            {
                Key = ClientToken,
                Label = "Client-side token",
                Pattern = "^(live|test)_[a-zA-Z0-9]{27}$",
                Description = "Opens Paddle's checkout in the customer's browser; it is public.",
            },
            new FieldDefinition
            {
                Key = TaxCategory,
                Label = "Tax category",
                Type = FieldType.Choice,
                Required = false,
                Choices = PaddleItems.Categories,
                Default = PaddleItems.Categories[0],
                Description = $"Of products without a {PaddleItems.CategoryMetadata} value in their metadata.",
            },
        ],
        Currencies = new HashSet<string>(PaddleMoney.Minimums.Keys, StringComparer.Ordinal),
        MinimumAmounts = PaddleMoney.Minimums,
        Capabilities = new ProviderCapabilities
        {
            MerchantOfRecord = true,
            Entry = new HashSet<CardEntry> { CardEntry.Embedded },
            SavesCards = CardSaving.None,
            Setup = CardSetup.None,
            ChargesSavedCards = false,
            Refunds = RefundSupport.Partial,
            AsynchronousRefunds = true,
            Voids = VoidSupport.None,
            FindByReference = ReferenceSearch.Any,
            Notifications = NotificationSupport.Verifiable,
        },
        CustomerData = new CustomerDataRequirements([new CustomerFieldRequirement(CustomerField.Email, null)], []),
        Seller = new SellerInfo("Paddle.com", new Uri("https://www.paddle.com/legal/checkout-buyer-terms"), new Uri("https://www.paddle.com/legal/privacy")),
        ContentSecurity = new Dictionary<ProviderEnvironment, ContentSecuritySources>
        {
            [ProviderEnvironment.Sandbox] = new()
            {
                Scripts = ["https://cdn.paddle.com"],
                Frames = ["https://sandbox-buy.paddle.com"],
                Styles = ["https://cdn.paddle.com", "https://sandbox-cdn.paddle.com"],
                Connections = ["https://sandbox-checkout-service.paddle.com"],
            },
            [ProviderEnvironment.Production] = new()
            {
                Scripts = ["https://cdn.paddle.com"],
                Frames = ["https://buy.paddle.com"],
                Styles = ["https://cdn.paddle.com"],
                Connections = ["https://checkout-service.paddle.com"],
            },
        },
    };

    /// <summary>The key and the token name their environment (PDL-1), so a mix-up is found before any call.</summary>
    public FieldProblem? CheckConnection(ProviderEnvironment environment, IReadOnlyDictionary<string, string> credentials, IReadOnlyDictionary<string, string> settings)
    {
        var live = environment == ProviderEnvironment.Production;
        if (credentials.TryGetValue(PaddleApi.ApiKey, out var key) && key.StartsWith("pdl_live_", StringComparison.Ordinal) != live)
        {
            return new FieldProblem(PaddleApi.ApiKey, live ? "This key is for Paddle's sandbox; a production connection needs a live key." : "This key is live; a sandbox connection needs a key of Paddle's sandbox.");
        }

        return settings.TryGetValue(ClientToken, out var token) && token.StartsWith("live_", StringComparison.Ordinal) != live
            ? new FieldProblem(ClientToken, live ? "This token is for Paddle's sandbox; a production connection needs a live token." : "This token is live; a sandbox connection needs a token of Paddle's sandbox.")
            : null;
    }

    /// <summary>
    /// The key, its environment and permissions, and then a small transaction that is canceled at once: it finds what
    /// would block the first sale, such as an account without a default payment link (PDL-4).
    /// </summary>
    public async Task<ConnectionTestResult> TestConnectionAsync(ProviderContext context, CancellationToken cancellationToken)
    {
        var root = await PaddleApi.GetAsync(context, "/", cancellationToken);
        if (root.Status is 401 or 403 || (root.Succeeded && root.Data.PropertyAt("caller", "account") is null))
        {
            return new ConnectionTestResult(false, "invalid_credentials", "The API key is not valid, or it has expired or been revoked.");
        }

        if (!root.Succeeded)
        {
            return new ConnectionTestResult(false, "unreachable", root.Message);
        }

        var expected = context.Environment == ProviderEnvironment.Production ? "production" : "sandbox";
        if (root.Data.TextAt("api", "environment") is { } environment && environment != expected)
        {
            return new ConnectionTestResult(false, "environment_mismatch", $"The key belongs to Paddle's {environment} environment, the connection to {expected}.");
        }

        var granted = root.Data.ArrayAt("caller", "permissions").Select(permission => permission.GetString()).ToHashSet(StringComparer.Ordinal);
        var missing = Permissions.Where(permission => !Grants(granted, permission)).ToList();
        if (missing.Count > 0)
        {
            return new ConnectionTestResult(false, "missing_permissions", $"The API key lacks these permissions: {string.Join(", ", missing)}.");
        }

        var line = new SaleLine
        {
            PriceId = context.ConnectionId,
            PriceKey = "connection test",
            PriceName = "Tahsil connection test",
            ProductName = "Tahsil connection test",
            Quantity = 1,
            UnitAmount = PaddleMoney.Minimums["USD"],
            Amount = PaddleMoney.Minimums["USD"],
        };
        var draft = await PaddleApi.PostAsync(
            context,
            "/transactions",
            new JsonObject { ["currency_code"] = "USD", ["items"] = new JsonArray(PaddleItems.Build(line, "USD", null, Category(context))) },
            cancellationToken);
        if (!draft.Succeeded || draft.Data.TextAt("id") is not { } id)
        {
            return new ConnectionTestResult(false, draft.Unavailable ? "unreachable" : draft.Code ?? "provider_error", draft.Message);
        }

        // A draft left open harms nobody: no customer has it, so a failure here is not the connection's.
        await PaddleApi.PatchAsync(context, $"/transactions/{id}", new JsonObject { ["status"] = "canceled" }, cancellationToken);
        return ConnectionTestResult.Success;
    }

    /// <summary>Finds or creates Paddle's customer (PDL-5), creates the transaction (PDL-6) and opens it over the page (PDL-10).</summary>
    public async Task<StartResult> StartAsync(ProviderContext context, StartRequest request, CancellationToken cancellationToken)
    {
        // The sale says what happens to the card: a trial is written ahead as a setup, because nothing is charged for it yet.
        if (request.Sale is not { } sale)
        {
            return StartResult.Failed(PaymentOutcome.Failure(FailureCode.InvalidRequest, providerMessage: "Paddle sells products; it does not charge amounts or save cards on their own."));
        }

        if (PaddleItems.UnknownCategory(sale.Lines) is { } problem)
        {
            return StartResult.Failed(PaymentOutcome.Failure(FailureCode.InvalidRequest, "unknown_tax_category", problem));
        }

        var customer = request.ProviderCustomer;
        if (customer is null)
        {
            var (found, failure) = await CustomerAsync(context, request.Customer, cancellationToken);
            if (found is null)
            {
                return StartResult.Failed(PaymentOutcome.Failure(PaddleFailures.Call(failure!), failure!.Code, failure.Message));
            }

            customer = found;
        }

        var items = new JsonArray([.. sale.Lines.Select(line => PaddleItems.Build(line, request.Amount.Currency, sale.TrialDays, Category(context)))]);
        var offered = PaddleItems.Canonical(items);
        var created = await PaddleApi.PostAsync(
            context,
            "/transactions",
            new JsonObject
            {
                ["customer_id"] = customer,
                ["currency_code"] = request.Amount.Currency,
                ["items"] = items,
                ["custom_data"] = new JsonObject { [PaymentData] = request.Reference, [CustomerData] = request.Customer.Id.ToString() },
            },
            cancellationToken);
        if (!created.Succeeded || created.Data.TextAt("id") is not { } transaction)
        {
            // Nobody was shown a transaction that got no answer, so nobody can pay it; the customer may try again.
            return StartResult.Failed(PaymentOutcome.Failure(PaddleFailures.Call(created), created.Code, created.Message)) with { ProviderCustomer = customer };
        }

        return new StartResult
        {
            Presentation = PaddleScripts.Checkout(context, transaction, request.ReturnUrl, request.Locale),
            ProviderData = new Dictionary<string, string> { [TransactionData] = transaction, [ItemsData] = offered },
            ProviderCustomer = customer,
        };
    }

    /// <summary>Reads the transaction Tahsil created, never one the return names (PDL-11), and waits a little for Paddle to complete it.</summary>
    public async Task<PaymentOutcome> CompleteAsync(ProviderContext context, CompleteRequest request, CancellationToken cancellationToken)
    {
        if (!request.ProviderData.TryGetValue(TransactionData, out var transaction))
        {
            return PaymentOutcome.Failure(FailureCode.InvalidRequest, providerMessage: "The payment has no Paddle transaction.");
        }

        for (var attempt = 0; ; attempt++)
        {
            var answer = await PaddleApi.GetAsync(context, $"/transactions/{transaction}", cancellationToken);
            if (!answer.Succeeded)
            {
                return PaymentOutcome.Unknown(answer.Message);
            }

            if (!IsCompleting(answer.Data) || attempt >= CompletionWaits.Count)
            {
                return await OutcomeAsync(context, answer.Data, request.ProviderData, cancellationToken);
            }

            await Task.Delay(CompletionWaits[attempt], context.Time, cancellationToken);
        }
    }

    public Task<PaymentOutcome> ChargeSavedCardAsync(ProviderContext context, ChargeRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Paddle charges saved cards only through its own subscriptions.");

    /// <summary>By the transaction Tahsil created, else among the customer's transactions by Tahsil's reference (PDL-14).</summary>
    public async Task<PaymentLookup> FindPaymentAsync(ProviderContext context, PaymentQuery query, CancellationToken cancellationToken)
    {
        if (TransactionOf(query) is { } known)
        {
            var answer = await PaddleApi.GetAsync(context, $"/transactions/{known}", cancellationToken);
            return answer switch
            {
                { Succeeded: true } => new PaymentLookup.Found(await OutcomeAsync(context, answer.Data, query.ProviderData, cancellationToken)),
                { Status: 404 } => new PaymentLookup.NotFound(),
                _ => new PaymentLookup.Unavailable(answer.Message),
            };
        }

        if (query.ProviderCustomer is not { } customer)
        {
            return new PaymentLookup.NotFound();
        }

        var (transactions, failure) = await PaddleApi.ListAsync(
            context,
            $"/transactions?customer_id={Uri.EscapeDataString(customer)}&origin=api&{Since("created_at", query.CreatedAt.AddHours(-1))}&per_page=30",
            cancellationToken);
        if (failure is not null)
        {
            return new PaymentLookup.Unavailable(failure.Message);
        }

        var match = transactions.FirstOrDefault(transaction => transaction.TextAt("custom_data", PaymentData) == query.Reference);
        if (match.TextAtOrNull("id") is not { } id)
        {
            return new PaymentLookup.NotFound();
        }

        // The start got no answer, so the customer never saw this transaction; it is closed to keep it that way.
        var closed = await CloseAsync(context, id, query.ProviderData, cancellationToken);
        return new PaymentLookup.Found(closed is { Status: PaymentStatus.Failed, FailureCode: FailureCode.Abandoned } ? closed with { FailureCode = FailureCode.NotSubmitted } : closed);
    }

    /// <summary>Closes an unpaid transaction so that a checkout left open elsewhere cannot be paid any more (PDL-15).</summary>
    public async Task<PaymentOutcome> CancelPaymentAsync(ProviderContext context, PaymentQuery query, CancellationToken cancellationToken)
    {
        if (TransactionOf(query) is { } transaction)
        {
            return await CloseAsync(context, transaction, query.ProviderData, cancellationToken);
        }

        return await FindPaymentAsync(context, query, cancellationToken) switch
        {
            PaymentLookup.Found found => found.Outcome,
            PaymentLookup.NotFound => PaymentOutcome.Failure(FailureCode.NotSubmitted),
            PaymentLookup.Unavailable unavailable => PaymentOutcome.Unknown(unavailable.Message),
            _ => PaymentOutcome.Unknown(),
        };
    }

    /// <summary>
    /// An adjustment (PDL-16): the whole transaction, or an amount spread over its lines. Paddle keeps nothing with an
    /// adjustment but its reason, so Tahsil's reference goes there.
    /// </summary>
    public async Task<RefundOutcome> RefundAsync(ProviderContext context, RefundRequest request, CancellationToken cancellationToken)
    {
        if (request.ProviderPaymentId is not { } transaction || !transaction.StartsWith("txn_", StringComparison.Ordinal))
        {
            return FailedRefund("invalid_request", "The payment has no Paddle transaction.");
        }

        var (adjustments, failure) = await AdjustmentsAsync(context, $"transaction_id={transaction}", cancellationToken);
        if (failure is not null)
        {
            return FailedRefund("provider_unavailable", failure.Message);
        }

        if (adjustments.FirstOrDefault(adjustment => PaddleReader.ReferenceOf(adjustment.TextAt("reason")) == request.Reference) is { ValueKind: JsonValueKind.Object } earlier)
        {
            return PaddleReader.RefundOutcome(earlier);
        }

        var body = new JsonObject
        {
            ["action"] = "refund",
            ["transaction_id"] = transaction,
            ["reason"] = $"{request.Reason ?? "requested"} [tahsil:{request.Reference}]",
        };
        var counted = adjustments.Where(adjustment => adjustment.TextAt("status") != "rejected").ToList();
        if (request.Amount.MinorUnits == request.PaymentAmount.MinorUnits && counted.Count == 0)
        {
            body["type"] = "full";
        }
        else
        {
            var sold = await PaddleApi.GetAsync(context, $"/transactions/{transaction}", cancellationToken);
            if (!sold.Succeeded)
            {
                return FailedRefund(sold.Unavailable ? "provider_unavailable" : "invalid_request", sold.Message);
            }

            if (Spread(sold.Data, counted, request.Amount.MinorUnits) is not { } items)
            {
                return FailedRefund("invalid_request", "Less than this amount is left to refund at Paddle.");
            }

            body["type"] = "partial";
            body["tax_mode"] = "internal";
            body["items"] = items;
        }

        var answer = await PaddleApi.PostAsync(context, "/adjustments", body, cancellationToken);
        return answer switch
        {
            { Succeeded: true } => PaddleReader.RefundOutcome(answer.Data),
            { Uncertain: true } => RefundOutcome.Unknown(answer.Message),
            { Code: "adjustment_pending_refund_request" } => FailedRefund("refund.in_progress", "Another refund of this payment waits for Paddle's approval."),
            { Unavailable: true } => FailedRefund("provider_unavailable", answer.Message),
            _ => FailedRefund("invalid_request", answer.Message),
        };
    }

    /// <summary>By the adjustment's ID, else by Tahsil's reference in its reason (PDL-17).</summary>
    public async Task<RefundLookup> FindRefundAsync(ProviderContext context, RefundQuery query, CancellationToken cancellationToken)
    {
        if (query.ProviderPaymentId is not { } transaction)
        {
            return new RefundLookup.NotFound();
        }

        var (adjustments, failure) = await AdjustmentsAsync(context, $"transaction_id={transaction}&action=refund", cancellationToken);
        if (failure is not null)
        {
            return new RefundLookup.Unavailable(failure.Message);
        }

        var match = adjustments.FirstOrDefault(adjustment => query.ProviderRefundId is { } id
            ? adjustment.TextAt("id") == id
            : PaddleReader.ReferenceOf(adjustment.TextAt("reason")) == query.Reference);
        return match.ValueKind == JsonValueKind.Object ? new RefundLookup.Found(PaddleReader.RefundOutcome(match)) : new RefundLookup.NotFound();
    }

    public Task<RemoveCardResult> RemoveSavedCardAsync(ProviderContext context, SavedCardReference card, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Tahsil keeps no card of a Paddle customer.");

    /// <summary>
    /// Verifies the signature (PDL-21) and says what the event's object means (PDL-20). The customer's own checkout is
    /// always asked about, since its custom data could have been written in the browser; what Paddle bills by itself is
    /// taken from the signed event.
    /// </summary>
    public Task<NotificationResult> HandleNotificationAsync(ProviderContext context, IncomingNotification notification, CancellationToken cancellationToken)
    {
        if (!PaddleSignature.IsValid(notification.Headers.GetValueOrDefault("Paddle-Signature"), notification.Body, context.Credential(NotificationSecret), context.Time.GetUtcNow()))
        {
            return Task.FromResult(NotificationResult.Rejected(new NotificationResponse(401, "text/plain", string.Empty)));
        }

        using var document = LenientJson.TryParse(System.Text.Encoding.UTF8.GetString(notification.Body));
        var type = document?.RootElement.TextAt("event_type");
        return Task.FromResult(new NotificationResult
        {
            Verified = true,
            ProviderEventId = document?.RootElement.TextAt("event_id"),
            EventType = type,
            Response = NotificationResponse.Ok,
            Updates = type is not null && document!.RootElement.PropertyAt("data") is { } data && Update(type, data) is { } update ? [update] : [],
        });
    }

    private static NotificationUpdate? Update(string type, JsonElement data)
    {
        if (type.StartsWith("subscription.", StringComparison.Ordinal))
        {
            return PaddleReader.Subscription(data) is { } subscription ? new NotificationUpdate.SubscriptionChanged(subscription) : null;
        }

        if (type.StartsWith("transaction.", StringComparison.Ordinal))
        {
            if (PaddleReader.IsCheckout(data))
            {
                // A decline changes nothing while the customer is still in Paddle's checkout.
                return type is "transaction.completed" or "transaction.canceled" && data.TextAt("custom_data", PaymentData) is { } reference
                    ? new NotificationUpdate.CheckPayment(reference)
                    : null;
            }

            return PaddleReader.Transaction(data) is { } transaction ? new NotificationUpdate.TransactionChanged(transaction) : null;
        }

        if (type.StartsWith("adjustment.", StringComparison.Ordinal))
        {
            return PaddleReader.Refund(data) switch
            {
                null => null,
                { Kind: ProviderRefundKind.Refund, Reference: { } reference } => new NotificationUpdate.Refund(reference, PaddleReader.RefundOutcome(data)),
                { } refund => new NotificationUpdate.RefundedByProvider(refund),
            };
        }

        return null;
    }

    /// <summary>Paddle has one customer per email address, which other customers of the merchant may share (PDL-5).</summary>
    private static async Task<(string? Customer, PaddleAnswer? Failure)> CustomerAsync(ProviderContext context, CustomerInfo customer, CancellationToken cancellationToken)
    {
        var created = await PaddleApi.PostAsync(
            context,
            "/customers",
            new JsonObject
            {
                ["email"] = customer.Email,
                ["name"] = customer.Name,
                ["locale"] = customer.Locale.StartsWith("tr", StringComparison.OrdinalIgnoreCase) ? "tr" : "en",
                ["custom_data"] = new JsonObject { [CustomerData] = customer.Id.ToString() },
            },
            cancellationToken);
        if (created.Succeeded && created.Data.TextAt("id") is { } id)
        {
            return (id, null);
        }

        if (created.Code != "customer_already_exists")
        {
            return (null, created);
        }

        var listed = await PaddleApi.GetAsync(context, $"/customers?email={Uri.EscapeDataString(customer.Email ?? string.Empty)}&status=active,archived", cancellationToken);
        if (!listed.Succeeded || listed.Data.EnumerateArray().FirstOrDefault() is not { ValueKind: JsonValueKind.Object } existing || existing.TextAt("id") is not { } known)
        {
            return (null, listed.Succeeded ? created : listed);
        }

        if (existing.TextAt("status") == "archived")
        {
            var restored = await PaddleApi.PatchAsync(context, $"/customers/{known}", new JsonObject { ["status"] = "active" }, cancellationToken);
            if (!restored.Succeeded)
            {
                return (null, restored);
            }
        }

        return (known, null);
    }

    /// <summary>
    /// How a transaction of the customer's checkout ended, with the subscription it started and any difference from what
    /// was offered (PDL-11, PDL-12). A subscription that cannot be read now leaves the payment pending: without it the
    /// purchase cannot be fulfilled.
    /// </summary>
    private static async Task<PaymentOutcome> OutcomeAsync(ProviderContext context, JsonElement data, IReadOnlyDictionary<string, string> providerData, CancellationToken cancellationToken)
    {
        var id = data.TextAt("id");
        if (data.TextAt("status") == "canceled")
        {
            return PaymentOutcome.Failure(FailureCode.Abandoned) with { ProviderPaymentId = id };
        }

        if (data.TextAt("status") != "completed" || IsCompleting(data) || PaddleReader.Transaction(data) is not { } transaction)
        {
            return new PaymentOutcome { Status = PaymentStatus.Pending, ProviderPaymentId = id };
        }

        ManagedSubscription? subscription = null;
        if (transaction.SubscriptionId is { } started && PaddleReader.HasRecurringItem(data))
        {
            var answer = await PaddleApi.GetAsync(context, $"/subscriptions/{started}", cancellationToken);
            subscription = answer.Succeeded ? PaddleReader.Subscription(answer.Data) : null;
            if (subscription is null)
            {
                return new PaymentOutcome { Status = PaymentStatus.Pending, ProviderPaymentId = id, ProviderFailureMessage = answer.Message };
            }
        }

        var sold = PaddleItems.Canonical(data.ArrayAt("items"));
        return new PaymentOutcome
        {
            Status = PaymentStatus.Succeeded,
            ProviderPaymentId = id,
            ChargedAmount = PaddleMoney.Amount(transaction.Charged, transaction.Currency),
            Transaction = transaction,
            Subscription = subscription,
            SaleChanged = Difference(data, providerData.GetValueOrDefault(ItemsData), sold),
        };
    }

    /// <summary>What was sold otherwise than offered (PDL-12). Tahsil offers no discounts of Paddle's, so one is a difference too.</summary>
    private static string? Difference(JsonElement transaction, string? offered, string sold)
    {
        if (offered is not null && offered != sold)
        {
            return $"offered {offered}, sold {sold}";
        }

        var discount = transaction.Int64At("details", "totals", "discount") ?? 0;
        return transaction.TextAt("discount_id") is not null || discount != 0
            ? $"offered without a discount, sold with {transaction.TextAt("discount_id") ?? "one"} of {discount.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            : null;
    }

    /// <summary>Paid, but not finished at Paddle: no invoice, or no subscription, yet.</summary>
    private static bool IsCompleting(JsonElement data) =>
        data.TextAt("status") == "paid" || (data.TextAt("status") == "completed" && data.TextAt("subscription_id") is null && PaddleReader.HasRecurringItem(data));

    private static async Task<PaymentOutcome> CloseAsync(ProviderContext context, string transaction, IReadOnlyDictionary<string, string> providerData, CancellationToken cancellationToken)
    {
        var closed = await PaddleApi.PatchAsync(context, $"/transactions/{transaction}", new JsonObject { ["status"] = "canceled" }, cancellationToken);
        if (closed.Succeeded && closed.Data.TextAt("status") == "canceled")
        {
            return PaymentOutcome.Failure(FailureCode.Abandoned) with { ProviderPaymentId = transaction };
        }

        // Too late, or no answer: the transaction says what happened.
        var answer = await PaddleApi.GetAsync(context, $"/transactions/{transaction}", cancellationToken);
        return answer.Succeeded ? await OutcomeAsync(context, answer.Data, providerData, cancellationToken) : PaymentOutcome.Unknown(answer.Message);
    }

    private static Task<(IReadOnlyList<JsonElement> Items, PaddleAnswer? Failure)> AdjustmentsAsync(ProviderContext context, string filter, CancellationToken cancellationToken) =>
        PaddleApi.ListAsync(context, $"/adjustments?{filter}&per_page=50", cancellationToken);

    /// <summary>An amount over the transaction's lines in order, each up to what earlier adjustments left of it; none when it does not fit.</summary>
    private static JsonArray? Spread(JsonElement transaction, IReadOnlyList<JsonElement> adjustments, long amount)
    {
        var adjusted = adjustments
            .Where(adjustment => adjustment.TextAt("action") is "refund" or "credit" or "chargeback")
            .SelectMany(adjustment => adjustment.ArrayAt("items"))
            .GroupBy(item => item.TextAt("item_id") ?? string.Empty, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Sum(item => Math.Abs(item.Int64At("totals", "total") ?? item.Int64At("amount") ?? 0)), StringComparer.Ordinal);
        var items = new JsonArray();
        foreach (var line in transaction.ArrayAt("details", "line_items"))
        {
            var id = line.TextAt("id") ?? string.Empty;
            var part = Math.Min(amount, (line.Int64At("totals", "total") ?? 0) - adjusted.GetValueOrDefault(id));
            if (part <= 0)
            {
                continue;
            }

            items.Add(new JsonObject { ["item_id"] = id, ["type"] = "partial", ["amount"] = part.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            amount -= part;
            if (amount == 0)
            {
                return items;
            }
        }

        return null;
    }

    private static RefundOutcome FailedRefund(string code, string message) => new() { Status = RefundStatus.Failed, FailureCode = code, FailureMessage = message };

    /// <summary>Only Paddle's own IDs are put into addresses; anything else is treated as unknown.</summary>
    private static string? TransactionOf(PaymentQuery query) =>
        new[] { query.ProviderData.GetValueOrDefault(TransactionData), query.ProviderPaymentId }.FirstOrDefault(id => id?.StartsWith("txn_", StringComparison.Ordinal) == true);

    private static string Category(ProviderContext context) => context.Setting(TaxCategory) is { Length: > 0 } category ? category : PaddleItems.Categories[0];

    private static string Since(string field, DateTimeOffset from) =>
        $"{field}%5BGTE%5D={Uri.EscapeDataString(from.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture))}";

    /// <summary>Write access includes read access.</summary>
    private static bool Grants(HashSet<string?> granted, string permission) =>
        granted.Contains(permission) || (permission.EndsWith(".read", StringComparison.Ordinal) && granted.Contains(string.Concat(permission.AsSpan(0, permission.Length - 5), ".write")));
}
