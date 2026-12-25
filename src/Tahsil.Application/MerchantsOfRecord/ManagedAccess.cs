using Tahsil.Application.Connections;
using Tahsil.Domain.Payments;
using Tahsil.Providers.Abstractions;

namespace Tahsil.Application.MerchantsOfRecord;

/// <summary>A merchant of record's connection with its adapter and context, ready for calls (ADP-19).</summary>
public sealed record ManagedCall(ProviderConnection Connection, IPaymentProvider Payments, IMerchantOfRecord Provider, ProviderContext Context)
{
    public SellerInfo Seller => Payments.Descriptor.Seller
        ?? throw new InvalidOperationException($"The {Payments.Descriptor.Key} adapter is a merchant of record without a seller.");
}

/// <summary>Tells merchants of record from other providers, by their capabilities alone (ADP-1).</summary>
public static class ManagedAccess
{
    public static bool IsMerchantOfRecord(this ProviderRegistry registry, ProviderConnection connection) =>
        registry.Find(connection.Provider)?.Descriptor.Capabilities.MerchantOfRecord == true;

    /// <summary>The name operators know the connection's provider by.</summary>
    public static string NameOf(this ProviderRegistry registry, ProviderConnection connection) =>
        registry.Find(connection.Provider)?.Descriptor.DisplayName ?? connection.Provider;

    /// <summary>The connection's adapter as a merchant of record, or <see langword="null"/> when it is none or cannot be used now.</summary>
    public static ManagedCall? ManagedFor(this ProviderAccess providers, ProviderConnection connection) =>
        providers.For(connection) is { Provider: IMerchantOfRecord provider } call ? new ManagedCall(connection, call.Provider, provider, call.Context) : null;
}
