using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Tahsil.Providers.Abstractions;

namespace Tahsil.Server.Tests.MerchantsOfRecord;

/// <summary>What the fake does with its next call instead of answering as usual.</summary>
internal abstract record Mishap
{
    /// <summary>It refuses, and nothing happened.</summary>
    public sealed record Refuses(ManagedRefusal Reason) : Mishap;

    /// <summary>The request never arrives, and nobody can tell.</summary>
    public sealed record LosesTheRequest : Mishap;

    /// <summary>It does what it was asked, and the answer is lost.</summary>
    public sealed record LosesTheAnswer : Mishap;
}

/// <summary>
/// A small merchant of record in memory (ADP-26): it sells in an overlay the test pays for, adds 20% tax to prices that
/// do not contain it, keeps subscriptions and transactions, and renews when the test says so. Its notifications are
/// prepared by what happens and delivered by the test, in any order, more than once, or never.
/// </summary>
internal sealed class FakeMerchantOfRecord(TimeProvider time) : IPaymentProvider, IMerchantOfRecord
{
    public const string ProviderKey = "mor";
    public const string SellerName = "Seller.example";
    public const string ApiKey = "mor_test_key";
    public const string Signature = "good";
    public const string TransactionData = "transaction";
    public const decimal TaxRate = 20;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Sold> _transactions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Running> _subscriptions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FakeRefund> _refunds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<NotificationUpdate>> _events = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<Mishap> _mishaps = new();
    private int _sequence;
    private DateTimeOffset _lastVersion = DateTimeOffset.MinValue;

    /// <summary>Whether it answers nobody now.</summary>
    public bool Away { get; set; }

    /// <summary>The reference of a payment it cannot tell about now.</summary>
    public string? SilentAbout { get; set; }

    /// <summary>Whether the next charges are declined.</summary>
    public bool Declines { get; set; }

    /// <summary>The currency it charges in instead of the one it was asked for.</summary>
    public string? ChargesIn { get; set; }

    /// <summary>Whether refunds wait for its approval.</summary>
    public bool RefundsWait { get; set; }

    /// <summary>What happens after it did what it was asked and before Tahsil hears it, once: its notification may be faster.</summary>
    public Func<Task>? BeforeAnswering { get; set; }

    /// <summary>What happens while a sale is on its way to it, once: it does not know the sale yet.</summary>
    public Func<Task>? BeforeStarting { get; set; }

    /// <summary>What it was last asked to sell.</summary>
    public Sale? LastSale { get; private set; }

    /// <summary>What it was asked to do, in order, such as <c>cancel sub_1 now</c>.</summary>
    public ConcurrentQueue<string> Calls { get; } = new();

    /// <summary>The events it would send, in the order they happened, until <see cref="TakeEvents"/> hands them over.</summary>
    public ConcurrentQueue<string> Outgoing { get; } = new();

    public ProviderDescriptor Descriptor { get; } = new()
    {
        Key = ProviderKey,
        DisplayName = "Mor",
        Credentials = [new FieldDefinition { Key = "apiKey", Label = "API key", Type = FieldType.Secret }],
        Settings = [new FieldDefinition { Key = "account", Label = "Account", Required = false }],
        Currencies = new HashSet<string> { "USD", "EUR" },
        MinimumAmounts = new Dictionary<string, long> { ["USD"] = 70, ["EUR"] = 70 },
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
        Seller = new SellerInfo(SellerName, new Uri("https://seller.example/buyer-terms"), new Uri("https://seller.example/privacy")),
        ContentSecurity = new Dictionary<ProviderEnvironment, ContentSecuritySources>
        {
            [ProviderEnvironment.Sandbox] = new() { Scripts = ["https://cdn.seller.example"], Frames = ["https://buy.seller.example"], Styles = ["https://cdn.seller.example"] },
        },
        Environments = new HashSet<ProviderEnvironment> { ProviderEnvironment.Sandbox },
    };

    /// <summary>The next calls that change or read subscriptions go wrong like this, one after the other.</summary>
    public void Next(params Mishap[] mishaps)
    {
        foreach (var mishap in mishaps)
        {
            _mishaps.Enqueue(mishap);
        }
    }

    // What happens at the provider: the customer pays, periods end, people act in its dashboard.

    /// <summary>The customer pays in the overlay; <paramref name="changed"/> are the prices and quantities they got to buy instead, if any.</summary>
    public string Pay(string reference, params (Guid Price, int Quantity)[] changed)
    {
        lock (_gate)
        {
            var sold = _transactions.Values.Single(candidate => candidate.Reference == reference);
            sold.Status.ShouldBe(ManagedTransactionStatus.Open, "an overlay that was closed cannot be paid");
            if (changed.Length > 0)
            {
                sold.Changed = string.Join(", ", changed.Select(item => $"{item.Price} × {item.Quantity}"));
                sold.Lines = [.. changed.Select(item => sold.Lines[0] with { PriceId = item.Price, Quantity = item.Quantity, Amount = (sold.Lines[0].UnitAmount ?? 0) * item.Quantity })];
            }

            sold.Currency = ChargesIn ?? sold.Currency;
            var now = time.GetUtcNow();
            var recurring = sold.Lines.Where(line => line.Interval is not null).ToList();
            if (recurring.Count > 0)
            {
                var trialEnd = sold.TrialDays is { } days ? now.AddDays(days) : (DateTimeOffset?)null;
                var subscription = new Running
                {
                    Id = $"sub_{Interlocked.Increment(ref _sequence)}",
                    Customer = sold.Customer,
                    Currency = sold.Currency,
                    Lines = recurring,
                    Status = trialEnd is null ? ManagedSubscriptionStatus.Active : ManagedSubscriptionStatus.Trialing,
                    StartedAt = now,
                    PeriodStart = now,
                    PeriodEnd = trialEnd ?? End(now, recurring[0].Interval!),
                    TrialStart = trialEnd is null ? null : now,
                    TrialEnd = trialEnd,
                };
                _subscriptions[subscription.Id] = subscription;
                sold.SubscriptionId = subscription.Id;
                (sold.PeriodStart, sold.PeriodEnd) = (subscription.PeriodStart, subscription.PeriodEnd);
                Touch(subscription);
            }

            Complete(sold, now);
            Tell(new NotificationUpdate.CheckPayment(reference));
            return sold.SubscriptionId ?? sold.Id;
        }
    }

    /// <summary>The period ends: a new one starts and is charged, or fails to be, and the notifications are ready.</summary>
    public string Renew(string subscription)
    {
        lock (_gate)
        {
            var running = _subscriptions[subscription];
            var now = time.GetUtcNow();
            if (running.CancelAt is { } cancelAt && cancelAt <= now)
            {
                End(running, now);
                return string.Empty;
            }

            (running.PeriodStart, running.PeriodEnd) = (running.PeriodEnd, End(running.PeriodEnd, running.Lines[0].Interval!));
            var sold = Transaction(running, running.Lines, ManagedTransactionReason.SubscriptionCycle, now);
            running.Status = Charge(sold, now) ? ManagedSubscriptionStatus.Active : ManagedSubscriptionStatus.PastDue;
            Touch(running);
            Tell(new NotificationUpdate.SubscriptionChanged(Snapshot(running)));
            Tell(new NotificationUpdate.TransactionChanged(Snapshot(sold)));
            return sold.Id;
        }
    }

    /// <summary>The provider tries an unpaid transaction again.</summary>
    public void Retry(string transaction)
    {
        lock (_gate)
        {
            var sold = _transactions[transaction];
            var now = time.GetUtcNow();
            var paid = Charge(sold, now);
            Tell(new NotificationUpdate.TransactionChanged(Snapshot(sold)));
            if (paid && sold.SubscriptionId is { } id && _subscriptions[id] is { Status: ManagedSubscriptionStatus.PastDue } running)
            {
                running.Status = ManagedSubscriptionStatus.Active;
                Touch(running);
                Tell(new NotificationUpdate.SubscriptionChanged(Snapshot(running)));
            }
        }
    }

    /// <summary>Someone ends the subscription at the provider, or it gives up collecting.</summary>
    public void CancelThere(string subscription)
    {
        lock (_gate)
        {
            End(_subscriptions[subscription], time.GetUtcNow());
        }
    }

    /// <summary>Someone changes the subscription at the provider.</summary>
    public void ChangeThere(string subscription, Action<Running> change)
    {
        lock (_gate)
        {
            change(_subscriptions[subscription]);
            Touch(_subscriptions[subscription]);
            Tell(new NotificationUpdate.SubscriptionChanged(Snapshot(_subscriptions[subscription])));
        }
    }

    /// <summary>The provider gives money back on its own, or a bank takes it.</summary>
    public string GiveBack(string transaction, long amount, ProviderRefundKind kind = ProviderRefundKind.Refund, string? again = null)
    {
        lock (_gate)
        {
            var sold = _transactions[transaction];
            var refund = new ManagedRefund
            {
                Id = again ?? $"adj_{Interlocked.Increment(ref _sequence)}",
                TransactionId = transaction,
                SubscriptionId = sold.SubscriptionId,
                Kind = kind,
                Status = RefundStatus.Succeeded,
                Amount = new Amount(amount, sold.Currency, 2),
            };
            _refunds[refund.Id] = new FakeRefund(null, refund);
            Tell(new NotificationUpdate.RefundedByProvider(refund));
            return refund.Id;
        }
    }

    /// <summary>The provider decides about a refund that waits.</summary>
    public void Decide(string transaction, bool approves)
    {
        lock (_gate)
        {
            var waiting = _refunds.Values.Single(refund => refund.Details.TransactionId == transaction && refund.Details.Status == RefundStatus.Pending);
            var decided = waiting with { Details = waiting.Details with { Status = approves ? RefundStatus.Succeeded : RefundStatus.Failed } };
            _refunds[decided.Details.Id] = decided;
            Tell(new NotificationUpdate.Refund(waiting.Reference!, Outcome(decided.Details)));
        }
    }

    /// <summary>The reference Tahsil gave the payment of a transaction.</summary>
    public string ReferenceOf(string transaction)
    {
        lock (_gate)
        {
            return _transactions[transaction].Reference;
        }
    }

    public ManagedSubscription Subscription(string id)
    {
        lock (_gate)
        {
            return Snapshot(_subscriptions[id]);
        }
    }

    public IReadOnlyList<ManagedTransaction> Transactions(string? subscription = null)
    {
        lock (_gate)
        {
            return [.. _transactions.Values.Where(sold => subscription is null || sold.SubscriptionId == subscription).Select(Snapshot)];
        }
    }

    public IReadOnlyList<ManagedRefund> Refunds()
    {
        lock (_gate)
        {
            return [.. _refunds.Values.Select(refund => refund.Details)];
        }
    }

    /// <summary>Every event that is ready, oldest first; they are taken out.</summary>
    public IReadOnlyList<string> TakeEvents()
    {
        var events = new List<string>();
        while (Outgoing.TryDequeue(out var next))
        {
            events.Add(next);
        }

        return events;
    }

    /// <summary>Prepares an event of its own making.</summary>
    public string Tell(params NotificationUpdate[] updates)
    {
        var id = $"evt_{Interlocked.Increment(ref _sequence)}";
        lock (_gate)
        {
            _events[id] = updates;
        }

        Outgoing.Enqueue(id);
        return id;
    }

    // What Tahsil calls.

    public Task<ConnectionTestResult> TestConnectionAsync(ProviderContext context, CancellationToken cancellationToken) => Task.FromResult(ConnectionTestResult.Success);

    public async Task<StartResult> StartAsync(ProviderContext context, StartRequest request, CancellationToken cancellationToken)
    {
        if (Away)
        {
            return StartResult.Failed(PaymentOutcome.Failure(FailureCode.ProviderUnavailable));
        }

        (var meanwhile, BeforeStarting) = (BeforeStarting, null);
        if (meanwhile is not null)
        {
            await meanwhile();
        }

        lock (_gate)
        {
            var sale = LastSale = request.Sale ?? throw new InvalidOperationException("Nothing is sold.");
            var sold = new Sold
            {
                Id = $"txn_{Interlocked.Increment(ref _sequence)}",
                Reference = request.Reference,
                Customer = request.ProviderCustomer ?? $"ctm_{request.Customer.Email}",
                Currency = request.Amount.Currency,
                Lines = sale.Lines,
                TrialDays = sale.TrialDays,
                Reason = sale.Lines.Any(line => line.Interval is not null) ? ManagedTransactionReason.SubscriptionCreate : ManagedTransactionReason.Checkout,
                CreatedAt = time.GetUtcNow(),
                VersionAt = Version(),
            };
            _transactions[sold.Id] = sold;
            Calls.Enqueue($"start {sold.Id}");
            return new StartResult
            {
                Presentation = new Presentation.Embed(
                    $"<div id=\"overlay\" data-transaction=\"{sold.Id}\" data-return=\"{WebUtility.HtmlEncode(request.ReturnUrl.AbsoluteUri)}\"></div><script nonce=\"{{nonce}}\">open()</script>", [new Uri("https://cdn.seller.example/checkout.js")]),
                ProviderData = new Dictionary<string, string> { [TransactionData] = sold.Id },
                ProviderCustomer = sold.Customer,
            };
        }
    }

    public Task<PaymentOutcome> CompleteAsync(ProviderContext context, CompleteRequest request, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(Away ? PaymentOutcome.Unknown() : OutcomeOf(request.ProviderData[TransactionData]));
        }
    }

    public Task<PaymentLookup> FindPaymentAsync(ProviderContext context, PaymentQuery query, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<PaymentLookup>(Away || SilentAbout == query.Reference ? new PaymentLookup.Unavailable()
                : _transactions.Values.FirstOrDefault(sold => sold.Reference == query.Reference) is { } found ? new PaymentLookup.Found(OutcomeOf(found.Id))
                : new PaymentLookup.NotFound());
        }
    }

    public Task<PaymentOutcome> CancelPaymentAsync(ProviderContext context, PaymentQuery query, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (Away || SilentAbout == query.Reference)
            {
                return Task.FromResult(PaymentOutcome.Unknown());
            }

            if (_transactions.Values.FirstOrDefault(sold => sold.Reference == query.Reference) is not { } found)
            {
                return Task.FromResult(PaymentOutcome.Failure(FailureCode.NotSubmitted));
            }

            Calls.Enqueue($"close {found.Id}");
            if (found.Status == ManagedTransactionStatus.Open)
            {
                found.Status = ManagedTransactionStatus.Canceled;
                found.VersionAt = Version();
            }

            return Task.FromResult(OutcomeOf(found.Id));
        }
    }

    public Task<RefundOutcome> RefundAsync(ProviderContext context, RefundRequest request, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (Away)
            {
                return Task.FromResult(RefundOutcome.Unknown());
            }

            var sold = _transactions[request.ProviderPaymentId!];
            Calls.Enqueue($"refund {sold.Id} {request.Amount.MinorUnits}");
            var refund = new FakeRefund(request.Reference, new ManagedRefund
            {
                Id = $"adj_{Interlocked.Increment(ref _sequence)}",
                TransactionId = sold.Id,
                SubscriptionId = sold.SubscriptionId,
                Kind = ProviderRefundKind.Refund,
                Status = RefundsWait ? RefundStatus.Pending : RefundStatus.Succeeded,
                Amount = request.Amount,
                Reference = request.Reference,
            });
            _refunds[refund.Details.Id] = refund;
            return Task.FromResult(Outcome(refund.Details));
        }
    }

    public Task<RefundLookup> FindRefundAsync(ProviderContext context, RefundQuery query, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<RefundLookup>(Away ? new RefundLookup.Unavailable()
                : _refunds.Values.FirstOrDefault(refund => refund.Reference == query.Reference) is { } found ? new RefundLookup.Found(Outcome(found.Details))
                : new RefundLookup.NotFound());
        }
    }

    public Task<NotificationResult> HandleNotificationAsync(ProviderContext context, IncomingNotification notification, CancellationToken cancellationToken)
    {
        if (notification.Headers.FirstOrDefault(header => header.Key.Equals("X-Signature", StringComparison.OrdinalIgnoreCase)).Value != Signature)
        {
            return Task.FromResult(NotificationResult.Rejected(new NotificationResponse(400, "text/plain", "bad signature")));
        }

        var id = JsonDocument.Parse(Encoding.UTF8.GetString(notification.Body)).RootElement.GetProperty("id").GetString()!;
        lock (_gate)
        {
            return Task.FromResult(new NotificationResult { Verified = true, ProviderEventId = id, EventType = "changed", Response = NotificationResponse.Ok, Updates = _events[id] });
        }
    }

    public Task<PaymentOutcome> ChargeSavedCardAsync(ProviderContext context, ChargeRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<RemoveCardResult> RemoveSavedCardAsync(ProviderContext context, SavedCardReference card, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<ManagedResult<ManagedSubscription>> GetSubscriptionAsync(ProviderContext context, string subscription, CancellationToken cancellationToken) =>
        AnswerAsync($"read {subscription}", () => _subscriptions.TryGetValue(subscription, out var running) ? ManagedResult.Ok(Snapshot(running)) : ManagedResult.Refused<ManagedSubscription>(ManagedRefusal.NotFound));

    public Task<ManagedResult<ManagedHistory>> GetHistoryAsync(ProviderContext context, string subscription, DateTimeOffset since, CancellationToken cancellationToken) =>
        AnswerAsync($"history {subscription}", () => ManagedResult.Ok(new ManagedHistory(
            [.. _transactions.Values.Where(sold => sold.SubscriptionId == subscription && sold.VersionAt >= since).OrderBy(sold => sold.CreatedAt).Select(Snapshot)],
            [.. _refunds.Values.Where(refund => refund.Details.SubscriptionId == subscription).Select(refund => refund.Details)])));

    public Task<ManagedResult<ManagedSubscription>> CancelAsync(ProviderContext context, string subscription, bool atPeriodEnd, CancellationToken cancellationToken) =>
        ActAsync($"cancel {subscription} {(atPeriodEnd ? "at period end" : "now")}", subscription, running =>
        {
            if (atPeriodEnd)
            {
                running.CancelAt = running.PeriodEnd;
            }
            else
            {
                (running.Status, running.CancelAt, running.CanceledAt) = (ManagedSubscriptionStatus.Canceled, null, time.GetUtcNow());
                CloseUnpaid(running);
            }

            return null;
        });

    public Task<ManagedResult<ManagedSubscription>> KeepAsync(ProviderContext context, string subscription, CancellationToken cancellationToken) =>
        ActAsync($"keep {subscription}", subscription, running =>
        {
            running.CancelAt = null;
            return null;
        });

    public Task<ManagedResult<ManagedSubscription>> ChangeAsync(ProviderContext context, ManagedChange change, CancellationToken cancellationToken) =>
        ActAsync($"change {change.Subscription} {change.Proration} to {string.Join('+', change.Lines.Select(line => $"{line.PriceKey}×{line.Quantity}"))}", change.Subscription, running =>
        {
            var due = change.Proration == ManagedProration.AlwaysInvoice && running.Status == ManagedSubscriptionStatus.Active ? Difference(running, change.Lines) : [];
            if (due.Sum(line => line.Amount) > 0)
            {
                if (Declines)
                {
                    return ManagedRefusal.PaymentDeclined;
                }

                var charged = Transaction(running, due, ManagedTransactionReason.SubscriptionUpdate, time.GetUtcNow());
                Complete(charged, time.GetUtcNow());
                Tell(new NotificationUpdate.TransactionChanged(Snapshot(charged)));
            }

            if (change.Lines[0].Interval != running.Lines[0].Interval)
            {
                (running.PeriodStart, running.PeriodEnd) = (time.GetUtcNow(), End(time.GetUtcNow(), change.Lines[0].Interval!));
            }

            running.Lines = change.Lines;
            return null;
        });

    public Task<ManagedResult<ManagedSubscription>> ChangeTrialEndAsync(ProviderContext context, string subscription, DateTimeOffset? endsAt, CancellationToken cancellationToken) =>
        ActAsync($"trial {subscription}", subscription, running =>
        {
            var now = time.GetUtcNow();
            running.TrialEnd = endsAt ?? now;
            running.PeriodEnd = running.TrialEnd.Value;
            if (endsAt is null)
            {
                running.Status = ManagedSubscriptionStatus.Active;
                (running.PeriodStart, running.PeriodEnd) = (now, End(now, running.Lines[0].Interval!));
                var first = Transaction(running, running.Lines, ManagedTransactionReason.SubscriptionCycle, now);
                Charge(first, now);
                Tell(new NotificationUpdate.TransactionChanged(Snapshot(first)));
            }

            return null;
        });

    public Task<ManagedResult<ManagedPreview>> PreviewChangeAsync(ProviderContext context, ManagedChange change, CancellationToken cancellationToken) =>
        AnswerAsync($"preview {change.Subscription}", () =>
        {
            var running = _subscriptions[change.Subscription];
            var due = change.Proration == ManagedProration.AlwaysInvoice && running.Status == ManagedSubscriptionStatus.Active ? Difference(running, change.Lines) : [];
            var immediate = due.Count > 0 ? Snapshot(Draft(running, due, ManagedTransactionReason.SubscriptionUpdate)) : null;
            return ManagedResult.Ok(new ManagedPreview
            {
                Immediate = immediate is { Total: > 0 } ? immediate : null,
                Credit = immediate is { Total: < 0 } ? -immediate.Total : 0,
                Next = Snapshot(Renewal(running, change.Lines)),
                NextBilledAt = Renewal(running, change.Lines).PeriodStart,
            });
        });

    public Task<ManagedResult<ManagedPreview>> PreviewRenewalAsync(ProviderContext context, string subscription, CancellationToken cancellationToken) =>
        AnswerAsync($"preview {subscription}", () => ManagedResult.Ok(new ManagedPreview
        {
            Next = Snapshot(Renewal(_subscriptions[subscription], _subscriptions[subscription].Lines)),
            NextBilledAt = _subscriptions[subscription].PeriodEnd,
        }));

    public Task<ManagedResult<Presentation>> StartCardUpdateAsync(ProviderContext context, string subscription, Uri returnUrl, string locale, CancellationToken cancellationToken) =>
        AnswerAsync($"card {subscription}", () => ManagedResult.Ok<Presentation>(new Presentation.Embed(
            $"<div id=\"card-form\" data-subscription=\"{subscription}\" data-return=\"{WebUtility.HtmlEncode(returnUrl.AbsoluteUri)}\"></div><script nonce=\"{{nonce}}\">open()</script>", [new Uri("https://cdn.seller.example/checkout.js")])));

    public Task<ManagedResult<Uri>> GetInvoiceDocumentAsync(ProviderContext context, string transaction, CancellationToken cancellationToken) =>
        AnswerAsync($"document {transaction}", () => ManagedResult.Ok(new Uri($"https://documents.seller.example/{transaction}.pdf")));

    public Task<ManagedResult<string>> UpdateCustomerAsync(ProviderContext context, string providerCustomer, CustomerInfo customer, CancellationToken cancellationToken) =>
        AnswerAsync($"customer {providerCustomer} {customer.Email}", () => ManagedResult.Ok(providerCustomer));

    public Presentation PaymentLinkPage(ProviderContext context, string locale) =>
        new Presentation.Embed("<div id=\"link\"></div><script nonce=\"{nonce}\">open()</script>", [new Uri("https://cdn.seller.example/checkout.js")]);

    public string PaymentLinkQuery(string transaction) => $"_txn={transaction}";

    private Task<ManagedResult<ManagedSubscription>> ActAsync(string call, string subscription, Func<Running, ManagedRefusal?> act) =>
        AnswerAsync(call, () =>
        {
            var running = _subscriptions[subscription];
            if (running.Status == ManagedSubscriptionStatus.Canceled)
            {
                return ManagedResult.Refused<ManagedSubscription>(ManagedRefusal.InvalidState);
            }

            if (act(running) is { } refusal)
            {
                return ManagedResult.Refused<ManagedSubscription>(refusal);
            }

            Touch(running);
            Tell(new NotificationUpdate.SubscriptionChanged(Snapshot(running)));
            return ManagedResult.Ok(Snapshot(running));
        });

    private async Task<ManagedResult<T>> AnswerAsync<T>(string call, Func<ManagedResult<T>> answer)
        where T : class
    {
        ManagedResult<T> answered;
        Func<Task>? meanwhile;
        lock (_gate)
        {
            Calls.Enqueue(call);
            if (Away)
            {
                return ManagedResult.Refused<T>(ManagedRefusal.Unavailable);
            }

            _mishaps.TryDequeue(out var mishap);
            if (mishap is Mishap.Refuses refuses)
            {
                return ManagedResult.Refused<T>(refuses.Reason);
            }

            var result = mishap is Mishap.LosesTheRequest ? null : answer();
            answered = mishap is null ? result! : ManagedResult.Refused<T>(ManagedRefusal.Unknown);
            (meanwhile, BeforeAnswering) = (BeforeAnswering, null);
        }

        if (meanwhile is not null)
        {
            await meanwhile();
        }

        return answered;
    }

    private void End(Running running, DateTimeOffset now)
    {
        (running.Status, running.CancelAt, running.CanceledAt) = (ManagedSubscriptionStatus.Canceled, null, now);
        CloseUnpaid(running);
        Touch(running);
        Tell(new NotificationUpdate.SubscriptionChanged(Snapshot(running)));
    }

    private void CloseUnpaid(Running running)
    {
        foreach (var unpaid in _transactions.Values.Where(sold => sold.SubscriptionId == running.Id && sold.Status == ManagedTransactionStatus.PastDue))
        {
            unpaid.Status = ManagedTransactionStatus.Canceled;
            unpaid.VersionAt = Version();
            Tell(new NotificationUpdate.TransactionChanged(Snapshot(unpaid)));
        }
    }

    private bool Charge(Sold sold, DateTimeOffset now)
    {
        if (!Declines)
        {
            Complete(sold, now);
            return true;
        }

        sold.Status = ManagedTransactionStatus.PastDue;
        sold.FailedAttempts++;
        sold.LastAttempt = new ManagedAttempt { At = now, FailureCode = FailureCode.InsufficientFunds, ProviderFailureCode = "not_enough_balance", CardBrand = "Visa", CardLast4 = "4242" };
        sold.VersionAt = Version();
        return false;
    }

    private void Complete(Sold sold, DateTimeOffset now)
    {
        sold.Status = ManagedTransactionStatus.Completed;
        sold.BilledAt = now;
        sold.InvoiceNumber = $"74-{Interlocked.Increment(ref _sequence):D5}";
        sold.LastAttempt = new ManagedAttempt { Succeeded = true, At = now, CardBrand = "Visa", CardLast4 = "4242", CardExpMonth = 12, CardExpYear = 2030 };
        sold.VersionAt = Version();
    }

    private Sold Transaction(Running running, IReadOnlyList<SaleLine> lines, ManagedTransactionReason reason, DateTimeOffset now)
    {
        var sold = Draft(running, lines, reason);
        sold.CreatedAt = now;
        sold.VersionAt = Version();
        _transactions[sold.Id] = sold;
        return sold;
    }

    private Sold Draft(Running running, IReadOnlyList<SaleLine> lines, ManagedTransactionReason reason) => new()
    {
        Id = $"txn_{Interlocked.Increment(ref _sequence)}",
        Reference = string.Empty,
        Customer = running.Customer,
        Currency = running.Currency,
        SubscriptionId = running.Id,
        Lines = lines,
        Reason = reason,
        PeriodStart = running.PeriodStart,
        PeriodEnd = running.PeriodEnd,
        CreatedAt = time.GetUtcNow(),
        VersionAt = time.GetUtcNow(),
    };

    /// <summary>The transaction of the next period, which starts when this one ends, or now with another interval.</summary>
    private Sold Renewal(Running running, IReadOnlyList<SaleLine> lines)
    {
        var start = lines[0].Interval == running.Lines[0].Interval ? running.PeriodEnd : End(time.GetUtcNow(), lines[0].Interval!);
        var sold = Draft(running, lines, ManagedTransactionReason.SubscriptionCycle);
        (sold.PeriodStart, sold.PeriodEnd) = (start, End(start, lines[0].Interval!));
        return sold;
    }

    /// <summary>The new lines less the old ones, as if no time of the period had passed.</summary>
    private static List<SaleLine> Difference(Running running, IReadOnlyList<SaleLine> lines) =>
        lines.Sum(line => line.Amount) == running.Lines.Sum(line => line.Amount)
            ? []
            : [.. lines, .. running.Lines.Select(line => line with { Amount = -line.Amount, UnitAmount = -line.UnitAmount })];

    private PaymentOutcome OutcomeOf(string transaction)
    {
        var sold = _transactions[transaction];
        return sold.Status switch
        {
            ManagedTransactionStatus.Canceled => PaymentOutcome.Failure(FailureCode.Abandoned) with { ProviderPaymentId = sold.Id },
            ManagedTransactionStatus.Completed => new PaymentOutcome
            {
                Status = PaymentStatus.Succeeded,
                ProviderPaymentId = sold.Id,
                ChargedAmount = new Amount(Snapshot(sold).Charged, sold.Currency, 2),
                Transaction = Snapshot(sold),
                Subscription = sold.SubscriptionId is { } id ? Snapshot(_subscriptions[id]) : null,
                SaleChanged = sold.Changed,
            },
            _ => new PaymentOutcome { Status = PaymentStatus.Pending, ProviderPaymentId = sold.Id },
        };
    }

    private static RefundOutcome Outcome(ManagedRefund refund) => new()
    {
        Status = refund.Status,
        ProviderRefundId = refund.Id,
        FailureCode = refund.Status == RefundStatus.Failed ? "rejected" : null,
        FailureMessage = refund.Status == RefundStatus.Failed ? "The seller rejected the refund." : null,
    };

    private static DateTimeOffset End(DateTimeOffset start, SaleInterval interval) => interval.Unit switch
    {
        SaleIntervalUnit.Day => start.AddDays(interval.Count),
        SaleIntervalUnit.Week => start.AddDays(7d * interval.Count),
        SaleIntervalUnit.Month => start.AddMonths(interval.Count),
        _ => start.AddYears(interval.Count),
    };

    private void Touch(Running running) => running.VersionAt = Version();

    /// <summary>The provider's clock: later with every change, even when the test's stands still.</summary>
    private DateTimeOffset Version() => _lastVersion = time.GetUtcNow() is var now && now > _lastVersion ? now : _lastVersion.AddTicks(10);

    private static ManagedSubscription Snapshot(Running running) => new()
    {
        Id = running.Id,
        ProviderCustomer = running.Customer,
        Status = running.Status,
        VersionAt = running.VersionAt,
        StartedAt = running.StartedAt,
        PeriodStart = running.PeriodStart,
        PeriodEnd = running.PeriodEnd,
        TrialStart = running.TrialStart,
        TrialEnd = running.TrialEnd,
        CancelAt = running.CancelAt,
        CanceledAt = running.CanceledAt,
        Items = [.. running.Lines.Select(line => new ManagedItem(line.PriceId == Guid.Empty ? null : line.PriceId, line.Quantity, line.ProductName))],
    };

    private static ManagedTransaction Snapshot(Sold sold)
    {
        var free = sold.TrialDays is not null;
        var lines = sold.Lines.Select(line =>
        {
            var amount = free && line.Interval is not null ? 0 : line.Amount;
            var tax = line.Tax == TaxBehavior.Inclusive
                ? (long)Math.Round(amount - (amount / (1 + (TaxRate / 100))), MidpointRounding.AwayFromZero)
                : (long)Math.Round(amount * TaxRate / 100, MidpointRounding.AwayFromZero);
            var subtotal = line.Tax == TaxBehavior.Inclusive ? amount - tax : amount;
            return new ManagedTransactionLine
            {
                PriceId = line.PriceId == Guid.Empty ? null : line.PriceId,
                Name = line.ProductName,
                Quantity = line.Quantity,
                Recurring = line.Interval is not null,
                Proration = sold.Reason == ManagedTransactionReason.SubscriptionUpdate,
                TaxPercentage = TaxRate,
                Subtotal = subtotal,
                Tax = tax,
                Total = subtotal + tax,
            };
        }).ToList();
        var total = lines.Sum(line => line.Total);
        var fee = sold.Status == ManagedTransactionStatus.Completed && total > 0 ? 50 + (total * 5 / 100) : (long?)null;
        return new ManagedTransaction
        {
            Id = sold.Id,
            SubscriptionId = sold.SubscriptionId,
            Status = sold.Status,
            Reason = sold.Reason,
            VersionAt = sold.VersionAt,
            CreatedAt = sold.CreatedAt,
            InvoiceNumber = total == 0 ? null : sold.InvoiceNumber,
            BilledAt = sold.BilledAt,
            PeriodStart = sold.PeriodStart,
            PeriodEnd = sold.PeriodEnd,
            Currency = sold.Currency,
            Subtotal = lines.Sum(line => line.Subtotal),
            Tax = lines.Sum(line => line.Tax),
            Total = total,
            Charged = total,
            Fee = fee,
            Earnings = fee is null ? null : lines.Sum(line => line.Subtotal) - fee,
            Lines = lines,
            LastAttempt = sold.LastAttempt,
            FailedAttempts = sold.FailedAttempts,
        };
    }

    private sealed record FakeRefund(string? Reference, ManagedRefund Details);

    /// <summary>A transaction as the provider keeps it.</summary>
    private sealed class Sold
    {
        public required string Id { get; init; }

        public required string Reference { get; init; }

        public required string Customer { get; init; }

        public required string Currency { get; set; }

        public required IReadOnlyList<SaleLine> Lines { get; set; }

        public int? TrialDays { get; init; }

        public required ManagedTransactionReason Reason { get; init; }

        public string? SubscriptionId { get; set; }

        public ManagedTransactionStatus Status { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        public DateTimeOffset VersionAt { get; set; }

        public DateTimeOffset? BilledAt { get; set; }

        public DateTimeOffset? PeriodStart { get; set; }

        public DateTimeOffset? PeriodEnd { get; set; }

        public string? InvoiceNumber { get; set; }

        public ManagedAttempt? LastAttempt { get; set; }

        public int FailedAttempts { get; set; }

        public string? Changed { get; set; }
    }

    /// <summary>A subscription as the provider keeps it.</summary>
    internal sealed class Running
    {
        public required string Id { get; init; }

        public required string Customer { get; init; }

        public required string Currency { get; init; }

        public required IReadOnlyList<SaleLine> Lines { get; set; }

        public ManagedSubscriptionStatus Status { get; set; }

        public DateTimeOffset VersionAt { get; set; }

        public DateTimeOffset StartedAt { get; init; }

        public DateTimeOffset PeriodStart { get; set; }

        public DateTimeOffset PeriodEnd { get; set; }

        public DateTimeOffset? TrialStart { get; init; }

        public DateTimeOffset? TrialEnd { get; set; }

        public DateTimeOffset? CancelAt { get; set; }

        public DateTimeOffset? CanceledAt { get; set; }
    }
}
