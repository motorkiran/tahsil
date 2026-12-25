using Tahsil.Domain.Catalog;
using Tahsil.Domain.Common;

namespace Tahsil.Domain.Payments;

public enum ConnectionEnvironment
{
    Sandbox,
    Production,
}

public enum ConnectionTestStatus
{
    Succeeded,
    Failed,
}

/// <summary>
/// An account at a payment provider that Tahsil charges through, with its encrypted credentials. A saved card is always
/// charged through the connection that saved it (PAY-5); a connection with payment methods or payments is disabled,
/// never deleted (DOM-9).
/// </summary>
public sealed class ProviderConnection : AggregateRoot
{
    public const int NameMaxLength = 100;
    public const int ProviderMaxLength = 32;
    public const int TestMessageMaxLength = 500;

    /// <summary>The largest verification charge, in minor units: it is a small charge, given back at once.</summary>
    public const long VerificationChargeMaxAmount = 10_000;

    private ProviderConnection()
    {
    }

    public Guid Id { get; private init; }

    public string Key { get; private init; } = string.Empty;

    /// <summary>The adapter's key, such as <c>iyzico</c>.</summary>
    public string Provider { get; private init; } = string.Empty;

    public string Name { get; private set; } = string.Empty;

    public ConnectionEnvironment Environment { get; private init; }

    /// <summary>The credentials as encrypted JSON, bound to the connection.</summary>
    public byte[] Credentials { get; private set; } = [];

    public IReadOnlyDictionary<string, string> Settings { get; private set; } = new Dictionary<string, string>();

    public bool IsEnabled { get; private set; }

    /// <summary>Since when an operator has paused new checkouts on the connection, such as during card testing (CHK-22).</summary>
    public DateTimeOffset? CheckoutsPausedAt { get; private set; }

    public DateTimeOffset? LastTestedAt { get; private set; }

    public ConnectionTestStatus? LastTestStatus { get; private set; }

    public string? LastTestMessage { get; private set; }

    /// <summary>When an operator's test payment last succeeded through the connection (ADP-18).</summary>
    public DateTimeOffset? LastTestPaymentAt { get; private set; }

    /// <summary>
    /// For providers that cannot save a card without a payment: the amount charged, and given back at once, to save one
    /// (ADP-15). Off when <see langword="null"/>.
    /// </summary>
    public long? VerificationChargeAmount { get; private set; }

    public DateTimeOffset CreatedAt { get; private init; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Creates a connection after checking its key and its name.</summary>
    /// <param name="key">The connection's key.</param>
    /// <param name="provider">The adapter's key.</param>
    /// <param name="name">The display name.</param>
    /// <param name="environment">The provider's environment.</param>
    /// <param name="encryptCredentials">Encrypts the credentials for the new connection's ID.</param>
    /// <param name="settings">The validated settings.</param>
    /// <param name="isEnabled">Whether the connection takes payments.</param>
    /// <param name="now">The time.</param>
    public static Result<ProviderConnection> Create(
        string key,
        string provider,
        string name,
        ConnectionEnvironment environment,
        Func<Guid, byte[]> encryptCredentials,
        IReadOnlyDictionary<string, string> settings,
        bool isEnabled,
        DateTimeOffset now)
    {
        // "routing" would be shadowed by the routing endpoint, /provider-connections/routing.
        if (!CatalogKey.IsValid(key) || key == "routing")
        {
            return ConnectionErrors.InvalidKey;
        }

        if (!Text.FitsRequired(name, NameMaxLength))
        {
            return ConnectionErrors.InvalidName;
        }

        var id = Guid.CreateVersion7(now);
        return new ProviderConnection
        {
            Id = id,
            Key = key,
            Provider = provider,
            Name = name.Trim(),
            Environment = environment,
            Credentials = encryptCredentials(id),
            Settings = settings,
            IsEnabled = isEnabled,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    public Result Update(string name, IReadOnlyDictionary<string, string> settings, bool isEnabled, DateTimeOffset now)
    {
        if (!Text.FitsRequired(name, NameMaxLength))
        {
            return ConnectionErrors.InvalidName;
        }

        Name = name.Trim();
        Settings = settings;
        IsEnabled = isEnabled;
        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>Turns verification charges on with their amount, or off with <see langword="null"/> (ADP-15).</summary>
    public Result SetVerificationCharge(long? amount, DateTimeOffset now)
    {
        if (amount is < 1 or > VerificationChargeMaxAmount)
        {
            return ConnectionErrors.InvalidVerificationCharge;
        }

        if (amount != VerificationChargeAmount)
        {
            VerificationChargeAmount = amount;
            UpdatedAt = now;
        }

        return Result.Success();
    }

    /// <summary>Stops or resumes new checkout payments on the connection (CHK-22); saved cards keep being charged.</summary>
    public void PauseCheckouts(bool paused, DateTimeOffset now)
    {
        if (paused == CheckoutsPausedAt is not null)
        {
            return;
        }

        CheckoutsPausedAt = paused ? now : null;
        UpdatedAt = now;
    }

    public void ReplaceCredentials(Func<Guid, byte[]> encryptCredentials, DateTimeOffset now)
    {
        Credentials = encryptCredentials(Id);
        UpdatedAt = now;
    }

    public void RecordTestPayment(DateTimeOffset succeededAt) => LastTestPaymentAt = succeededAt;

    public void RecordTest(ConnectionTestStatus status, string? message, DateTimeOffset now)
    {
        LastTestedAt = now;
        LastTestStatus = status;
        var text = Text.Normalize(message);
        LastTestMessage = text is { Length: > TestMessageMaxLength } ? text[..TestMessageMaxLength] : text;
    }
}

/// <summary>Which connection serves a currency for customer-present payments (PAY-4); one per currency.</summary>
public sealed class ConnectionCurrency
{
    private ConnectionCurrency()
    {
    }

    public string Currency { get; private init; } = string.Empty;

    public Guid ConnectionId { get; private init; }

    public DateTimeOffset CreatedAt { get; private init; }

    public static ConnectionCurrency Create(string currency, Guid connectionId, DateTimeOffset now) =>
        new() { Currency = currency, ConnectionId = connectionId, CreatedAt = now };
}

/// <summary>A provider's own customer for one of Tahsil's customers, such as Stripe's <c>cus_…</c>, kept per connection.</summary>
public sealed class ProviderCustomer
{
    public const int ReferenceMaxLength = 200;

    private ProviderCustomer()
    {
    }

    public Guid CustomerId { get; private init; }

    public Guid ConnectionId { get; private init; }

    public string Reference { get; private set; } = string.Empty;

    /// <summary>
    /// Another customer of Tahsil's has the same provider customer: a merchant of record keeps one per email address
    /// (DOM-24). Nothing may be looked up from the provider's customer back to Tahsil's.
    /// </summary>
    public bool IsShared { get; private init; }

    /// <summary>Non-secret adapter data.</summary>
    public IReadOnlyDictionary<string, string> Data { get; private set; } = new Dictionary<string, string>();

    public DateTimeOffset CreatedAt { get; private init; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static ProviderCustomer Create(Guid customerId, Guid connectionId, string reference, DateTimeOffset now, bool isShared = false) => new()
    {
        CustomerId = customerId,
        ConnectionId = connectionId,
        Reference = reference,
        IsShared = isShared,
        CreatedAt = now,
        UpdatedAt = now,
    };

    /// <summary>The customer is another one of the provider's from now on.</summary>
    public void Follow(string reference, DateTimeOffset now)
    {
        if (Reference != reference)
        {
            Reference = reference;
            UpdatedAt = now;
        }
    }
}
