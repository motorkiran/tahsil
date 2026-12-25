using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace Tahsil.Contracts;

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

/// <summary>A credential or setting a provider's connections take.</summary>
/// <param name="Key">The key in <c>credentials</c> or <c>settings</c>.</param>
/// <param name="Label">A label for forms.</param>
/// <param name="Type"><c>text</c>, <c>secret</c>, <c>number</c>, <c>boolean</c>, <c>choice</c> or <c>url</c>.</param>
/// <param name="Required">Whether a connection must have it.</param>
/// <param name="Description">Where to find the value, or what it changes.</param>
/// <param name="Choices">The values of a <c>choice</c> field.</param>
/// <param name="Default">The value when none is given.</param>
public sealed record ProviderFieldResponse(string Key, string Label, string Type, bool Required, string? Description, IReadOnlyList<string>? Choices, string? Default);

/// <summary>
/// What a provider can do; values are snake_case names. A <c>merchantOfRecord</c> is the seller: it decides the tax,
/// issues the invoices and renews the subscriptions.
/// </summary>
public sealed record ProviderCapabilitiesResponse(
    IReadOnlyList<string> Entry,
    string SavesCards,
    string Setup,
    bool ChargesSavedCards,
    string Refunds,
    bool AsynchronousRefunds,
    string Voids,
    string FindByReference,
    string Notifications,
    bool IdempotentCharges,
    bool MerchantOfRecord);

/// <summary>A payment provider Tahsil has an adapter for.</summary>
public sealed record ProviderResponse(
    string Key,
    string Name,
    IReadOnlyList<ConnectionEnvironment> Environments,
    IReadOnlyList<string> Currencies,
    IReadOnlyDictionary<string, long> MinimumAmounts,
    IReadOnlyList<ProviderFieldResponse> Credentials,
    IReadOnlyList<ProviderFieldResponse> Settings,
    ProviderCapabilitiesResponse Capabilities);

/// <summary>Whether a credential is set; credentials are never returned (SEC-9).</summary>
/// <param name="Set">Whether the connection has a value.</param>
/// <param name="Last4">The last four characters of values long enough to keep them secret.</param>
public sealed record CredentialState(bool Set, string? Last4);

public sealed record ConnectionTestResponse(ConnectionTestStatus Status, string? Message, DateTimeOffset TestedAt);

/// <summary>
/// For providers that cannot save a card without a payment (capability <c>setup: verification_charge</c>): saving a
/// card without a purchase charges <paramref name="Amount"/> with the customer present and gives it back at once, by a
/// void on the same day or a refund. Without it, setup sessions and trials that collect a card are unavailable on the
/// connection.
/// </summary>
/// <param name="Enabled">Whether setups use a verification charge.</param>
/// <param name="Amount">Minor units, 1 to 10,000; the provider's minimum for the currency when that is higher.</param>
public sealed record VerificationCharge(bool Enabled, long Amount = 100);

/// <summary>A connection to a payment provider. Its credentials are never returned.</summary>
/// <param name="Id">The ID.</param>
/// <param name="Key">The key the merchant gave it.</param>
/// <param name="Provider">The provider's key.</param>
/// <param name="Name">The name operators see.</param>
/// <param name="Environment">Whether it uses the provider's sandbox.</param>
/// <param name="Enabled">Whether it takes new payments.</param>
/// <param name="CheckoutsPaused">Whether checkout pages wait while renewals go on.</param>
/// <param name="Credentials">Which credentials are set.</param>
/// <param name="Settings">The provider's settings.</param>
/// <param name="Currencies">The currencies routed to it.</param>
/// <param name="NotificationUrl">Where the provider sends its notifications; enter it in the provider's panel.</param>
/// <param name="PaymentLinkUrl">For a merchant of record: the page its own payment links open; enter it in the provider's panel. None for others.</param>
/// <param name="LastTest">The last test of the credentials.</param>
/// <param name="LastTestPaymentAt">When a test payment last passed.</param>
/// <param name="VerificationCharge">How cards are saved without a purchase, where that takes a charge.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="UpdatedAt">When it last changed.</param>
public sealed record ConnectionResponse(
    Guid Id,
    string Key,
    string Provider,
    string Name,
    ConnectionEnvironment Environment,
    bool Enabled,
    bool CheckoutsPaused,
    IReadOnlyDictionary<string, CredentialState> Credentials,
    IReadOnlyDictionary<string, JsonElement> Settings,
    IReadOnlyList<string> Currencies,
    Uri NotificationUrl,
    Uri? PaymentLinkUrl,
    ConnectionTestResponse? LastTest,
    DateTimeOffset? LastTestPaymentAt,
    VerificationCharge? VerificationCharge,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record CreateConnectionRequest
{
    [Required]
    public required string Key { get; init; }

    /// <summary>A provider key from <c>GET /providers</c>.</summary>
    [Required]
    public required string Provider { get; init; }

    [Required]
    public required string Name { get; init; }

    public required ConnectionEnvironment Environment { get; init; }

    /// <summary>The provider's credential fields. Stored encrypted and never returned.</summary>
    public IReadOnlyDictionary<string, string>? Credentials { get; init; }

    /// <summary>The provider's setting fields, as strings, numbers or booleans.</summary>
    public IReadOnlyDictionary<string, JsonElement>? Settings { get; init; }

    /// <summary>Off when omitted.</summary>
    public VerificationCharge? VerificationCharge { get; init; }

    public bool Enabled { get; init; } = true;
}

/// <summary>
/// Changes a connection. Credentials and settings merge: the fields given replace the current values, the others stay;
/// an empty credential or a <c>null</c> setting removes an optional field. The key, provider and environment never change.
/// </summary>
public sealed record UpdateConnectionRequest
{
    public string? Name { get; init; }

    public IReadOnlyDictionary<string, string>? Credentials { get; init; }

    public IReadOnlyDictionary<string, JsonElement>? Settings { get; init; }

    /// <summary>Unchanged when omitted.</summary>
    public VerificationCharge? VerificationCharge { get; init; }

    public bool? Enabled { get; init; }

    /// <summary>Pauses or resumes new checkouts on the connection, such as during card testing (CHK-22); saved cards keep being charged.</summary>
    public bool? CheckoutsPaused { get; init; }
}
