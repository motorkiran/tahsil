# Selling abroad with Paddle

> **Preview.** The Paddle connection is written from Paddle's documentation and tested against recorded exchanges and
> a stand-in for Paddle. It has not yet been run against Paddle's sandbox or a live account. Try your own flows in the
> sandbox before you rely on it.

This guide connects a Tahsil installation to [Paddle](https://www.paddle.com). Paddle is a **merchant of record**: it
buys your product from you and sells it to your customer. It takes the payment, works out and pays the sales tax of the
customer's country, issues the invoice, renews the subscription and retries failed payments. Tahsil opens Paddle's
checkout with the prices of your own catalog, follows what Paddle does, and passes on the changes made through Tahsil's
API, admin panel and customer portal. Your application keeps using the same API and webhooks as with any other provider.

## Is it for you?

| Choose Paddle when | Choose another provider when |
|---|---|
| You sell software or other digital products abroad | You sell physical goods, or services unrelated to software: Paddle does not take them |
| You do not want to handle foreign sales tax and invoices | You sell mostly in Türkiye and issue your own e-Fatura or e-Arşiv invoices |
| You accept Paddle's fee for that | You need usage-based prices, Tahsil's coupons or trials without a card (see [Limits](#limits)) |

You can use both: route `USD` and `EUR` to Paddle, and `TRY` to iyzico, PayTR or Craftgate.

## What is different

| | Other providers | Paddle |
|---|---|---|
| Seller | You | Paddle, which the checkout page says |
| Tax | Your tax rates | Paddle's, by the customer's country |
| Invoice to the customer | Yours | Paddle's: **you must not issue one** (see [step 6](#6-prepare-your-application)) |
| Renewals and retries | Tahsil's workers and [dunning](../concepts/dunning.md) | Paddle's, by the settings in its dashboard |
| Emails about payments | Tahsil's | Paddle's; Tahsil still writes about changed and canceled subscriptions and about price changes |
| The customer's card | A token in Tahsil | Only at Paddle |
| Refunds | At once or within the provider's rules | Paddle approves them first, which can take days |
| Test mode's clock | Moves renewals | Does not: Paddle renews in real time |

## Before you start

You need a Paddle account; start with a [sandbox account](https://sandbox-vendors.paddle.com/signup), which is free and
apart from the live one. Selling for real also needs Paddle's approval of the domain that serves Tahsil's pages
(`PublicUrl`), under **My account → Settings → Website approval**. A subdomain such as `billing.example.com` needs its own
approval, even when `example.com` has one. Your website must also say that Paddle is the seller, as Paddle's terms
require; Tahsil's pages already do.

## 1. Prepare Paddle

In Paddle's dashboard:

1. **Developer tools → Authentication → API keys**: create a key with **write** access to customers, transactions,
   subscriptions and adjustments, **read** access to addresses, and nothing else. In particular, leave out customer
   portal sessions. Note when the key expires, and replace it before then.
2. **Developer tools → Authentication → Client-side tokens**: create a token. It opens Paddle's checkout in the
   customer's browser, and is public by design.
3. **Developer tools → Notifications**: create a destination of the type *webhook* with your installation's address for
   now, such as `https://billing.example.com/`; step 3 corrects it. Select these events, and copy the destination's
   secret key:
   `transaction.completed`, `transaction.canceled`, `transaction.payment_failed`, `transaction.past_due`,
   `subscription.activated`, `subscription.trialing`, `subscription.updated`, `subscription.past_due`,
   `subscription.paused`, `subscription.resumed`, `subscription.canceled`, `adjustment.created` and
   `adjustment.updated`.
4. **Retain → Payment recovery**: choose **Cancel subscription** for when recovery fails. Tahsil has no paused
   subscriptions: one that Paddle pauses shows as `past_due` with an attention item.

## 2. Create the connection

A Test mode installation takes sandbox connections, with keys that start with `pdl_sdbx_` and tokens that start with
`test_`. A Live mode installation takes production connections, with `pdl_live_` and `live_`.

**In the admin panel**, open **Provider connections**, choose **Create connection**, pick **Paddle**, and enter:

| Field | Value |
|---|---|
| Key | A name for the connection, such as `paddle-main` |
| API key | From step 1. Tahsil stores it encrypted and never shows it again. |
| Notification secret key | The secret key of the notification destination, also stored encrypted |
| Client-side token | From step 1 |
| Tax category | What you sell, `saas` unless you choose another. Paddle must have approved the category for your account. |

**In a provisioning file**, keep the secrets in configuration, not in the file:

```json
{
  "providerConnections": [
    {
      "key": "paddle-main",
      "provider": "paddle",
      "name": "Paddle",
      "environment": "production",
      "currencies": ["USD", "EUR"],
      "credentials": { "apiKey": "${Paddle:ApiKey}", "notificationSecret": "${Paddle:NotificationSecret}" },
      "settings": { "clientToken": "live_…", "taxCategory": "saas" }
    }
  ]
}
```

Then set `Paddle__ApiKey` and `Paddle__NotificationSecret` in Tahsil's environment.

A product of another category names its own in its metadata: `"paddle_tax_category": "ebooks"`.

## 3. Enter the connection's addresses in Paddle

The connections page, and `GET /api/v1/provider-connections`, show two addresses for the connection:

| Address | Where it goes in Paddle |
|---|---|
| Notification URL, `https://billing.example.com/provider-notifications/{connection ID}` | The notification destination of step 1 |
| Default payment link, `https://billing.example.com/pay/{connection ID}` | **Checkout → Checkout settings → Default payment link**. Paddle creates no transaction without one, and its own emails link to it. |

Then **test the connection**. The test checks the key, its environment and its permissions, and creates a small
transaction that it cancels at once, so that whatever would stop your first sale shows now. The canceled transaction
stays visible in Paddle as "Tahsil connection test".

## 4. Route your currencies

In **Provider connections**, choose **Route currencies** and route the currencies you sell through Paddle to the
connection. Checkout sessions in those currencies are sold by Paddle from then on. Subscriptions that already run stay
where they are: a subscription belongs to the connection it was sold through for its whole life.

Tahsil sends each price as it is in your catalog; you create no products in Paddle. Whether a price includes tax comes
from its tax rate: with an inclusive rate the customer pays exactly your price, with an exclusive one Paddle adds the
tax, and without a rate the setting of your Paddle account decides. The percentage always comes from Paddle.

## 5. Try it

With a Test mode installation, a sandbox connection and a public address (any tunnel works):

1. Create a checkout session for a one-time price in a currency routed to Paddle, and open its URL. The page says who
   the seller is; **Continue to payment** opens Paddle's checkout over it.
2. Pay with the test card `4242 4242 4242 4242`, any name, any future expiry date and any CVC. For 3D Secure, use
   `4000 0038 0000 0446`.
3. You return to the success URL, and your webhook endpoint receives `checkout.completed`, `invoice.paid` and
   `payment.succeeded`.
4. Buy a subscription, and move its next billing date to half an hour ahead in Paddle's dashboard to see a renewal.
5. Refund a payment in the admin panel. The sandbox approves refunds every ten minutes; the refund stays `processing`
   until then.

**Run a test payment** is not offered for Paddle, since Paddle sells products rather than taking amounts. On a live
installation, buy your cheapest product with a real card and refund it.

## 6. Prepare your application

The API and events are the same, with two additions:

- **`issuedBy`** on invoices and invoice events is `tahsil` or `provider`. If your application issues e-Fatura or
  e-Arşiv invoices from `invoice.paid`, **skip the events with `issuedBy: "provider"`**: Paddle has already invoiced the
  customer, and `number` is Paddle's invoice number. How to account for Paddle's payouts to you is a question for your
  accountant; the payment's page in the admin panel shows Paddle's fee and your earnings.
- **`managedBy`** on subscriptions names the connection, the provider and the subscription's ID there; it is `null` for
  the subscriptions that Tahsil runs. Events have the connection's key. `subscription.renewed` has no `invoiceId` for
  managed subscriptions; the `invoice.paid` event follows.

Some requests can also fail in new ways, because Paddle has the last word:

| Code | Status | Meaning |
|---|---|---|
| `checkout.not_supported_by_connection` | 400 | The session asks for something Paddle cannot sell (see [Limits](#limits)) |
| `subscription.checkout_required` | 400 | Subscriptions of a currency routed to Paddle start with a checkout, not with `POST /subscriptions` |
| `subscription.not_supported_by_provider` | 400 | The change does not exist for managed subscriptions |
| `subscription.change_payment_failed` | 409 | The payment for an upgrade was declined. Nothing changed: the customer keeps the old plan. |
| `subscription.change_in_progress`, `subscription.provider_locked` | 409 | Another change, a renewal or a refund is under way: try again later |
| `subscription.provider_refused` | 409 | Paddle refused the change; the message has its reason |
| `subscription.provider_unavailable` | 503 | Paddle did not answer, and nothing changed: try again |
| `subscription.change_unconfirmed` | 503 | Paddle did not say whether it made the change. Tahsil finds out within minutes; read the subscription before you ask again. |
| `invoice.issued_by_provider` | 409 | Paddle's invoices cannot be changed, sent, paid or voided in Tahsil |

## Good to know

- **Lost notifications.** Tahsil also reads each subscription from Paddle: shortly after the sale, when a renewal is
  late, daily while it is past due, and at least once a week. **Sync now** on the subscription's page, or
  `POST /api/v1/subscriptions/{id}/sync`, does it at once.
- **Upgrades and downgrades.** A change now is prorated and charged by Paddle, and `POST …/preview` shows Paddle's own
  calculation. A change at the period's end is sent to Paddle at once, without a charge, but the customer keeps the old
  plan in Tahsil and Kimlik until the new period starts.
- **Price increases.** Tahsil's thirty days' notice is a rule for sellers, and here Paddle is the seller. Give
  individual customers good notice anyway: an increase waits for the period's end, and Tahsil tells them by email.
- **Refunds.** Always refund through Tahsil or Paddle, never by another way: Paddle's terms forbid it. A second refund
  of the same payment waits until Paddle has decided about the first. Refunds and chargebacks that Paddle decides on
  its own appear in Tahsil with the reasons `provider_decision` and `chargeback`, and a chargeback raises an attention
  item.
- **The portal.** Customers change plans, replace their card on Paddle's form, open Paddle's invoices and cancel at the
  period's end in Tahsil's [portal](../concepts/portal.md). For withdrawals and refunds it sends them to Paddle, which
  handles both under its own terms.
- **Changes in Paddle's dashboard.** A cancellation made there, or by the customer from Paddle's emails, arrives in
  Tahsil. Change plans in Tahsil, not in Paddle: Tahsil cannot tell which of its prices an item added there stands
  for, and raises an attention item.
- **Tampering.** The checkout runs in the customer's browser, so Tahsil compares what Paddle sold with what it asked
  Paddle to sell. If they differ, nothing is delivered, the payment is refunded, and an attention item shows both.
- **Disabling the connection** stops new sales only. Paddle keeps renewing its subscriptions, and Tahsil keeps following
  them. To stop them, cancel them.
- **Deleting a customer** ends their subscriptions in Tahsil at once and cancels them at Paddle. Paddle keeps its own
  record of the buyer as the seller; the customer asks Paddle to erase it.
- **Shared customers.** Paddle has one customer for each email address. When two of your customers use the same address,
  a new email or name of one of them is not sent to Paddle, and an attention item asks you to settle it there. The same
  goes for a customer Paddle already had before Tahsil sold to them.

## Limits

Not available for sales through Paddle: usage-based prices, Tahsil's coupons and promotion codes, trials without a
card, saving a card without a purchase (`setup` mode), pausing, a cancellation at a chosen date, a change of interval
at the period's end, and `Tahsil:Dunning`. Invoices you send yourself (`send_invoice`) in a currency routed to Paddle
remain possible as your own sales outside Paddle, paid by bank transfer.

Paddle's smallest amount is $0.70, €0.65, £0.55 or ₺27, and similar in its other currencies.

## Troubleshooting

| Symptom | Cause |
|---|---|
| The key or token is refused when you save the connection | A sandbox key on a production connection, or the other way round; or a legacy key, which has no permissions: create a new one |
| The connection test fails with `missing_permissions` | The message names the permissions the key lacks (step 1) |
| The connection test fails with `transaction_default_checkout_url_not_set` | The default payment link is missing (step 3) |
| The connection test fails with `transaction_checkout_not_enabled` | Paddle has not approved your account or website yet |
| Customers see nothing after **Continue to payment** | Paddle has not approved the domain, or a proxy in front of Tahsil replaces its `Content-Security-Policy` header |
| Payments stay `processing` after customers return | The notification destination is missing or points elsewhere; reconciliation still settles them within minutes |
| Notifications are rejected with 400 | The connection's secret is not the destination's |
| An attention item says that a subscription is paused at Paddle | Payment recovery is set to pause (step 1); resume or cancel the subscription in Paddle |
