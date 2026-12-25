namespace Tahsil.Domain.Invoices;

public enum InvoiceStatus
{
    Draft,
    Open,
    Paid,
    Void,
    Uncollectible,
}

public enum BillingReason
{
    SubscriptionCreate,
    SubscriptionCycle,
    SubscriptionUpdate,
    SubscriptionCancel,
    Checkout,
    Manual,
}

/// <summary>Who issued an invoice, and so who may ask the customer to pay it (INV-29).</summary>
public enum InvoiceIssuer
{
    Tahsil,

    /// <summary>A merchant of record, which is the seller; Tahsil keeps a record of its invoice.</summary>
    Provider,
}

public enum CollectionMethod
{
    ChargeAutomatically,
    SendInvoice,
}

public enum InvoiceLineType
{
    Subscription,
    Usage,
    Proration,
    OneTime,
    Item,
}
