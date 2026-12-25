using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Tahsil.Application.Checkout;
using Tahsil.Application.Invoices;
using Tahsil.Application.Portal;
using Tahsil.Domain.Portal;
using Tahsil.Providers.Abstractions;
using Tahsil.Server.Hosting;
using Tahsil.Server.Ui;

namespace Tahsil.Server.Pages.Portal;

/// <summary>
/// A new card for a subscription that a merchant of record runs (PRT-14), in the provider's own form: Tahsil writes no
/// payment and saves no card. The provider sends the customer back here once it is done.
/// </summary>
[RunsScripts]
public sealed class CardModel(
    PortalPages pages, PortalManagedSubscriptions subscriptions, RequestThrottle throttle, IOptions<MerchantOptions> merchant, IOptions<BillingOptions> billing)
    : PortalPageModel(pages, throttle, merchant, billing), IContentSecurityPolicySources
{
    public PortalManaged Subscription { get; private set; } = null!;

    /// <summary>The provider's form; none when it does not answer now.</summary>
    public Presentation.Embed? Embed { get; private set; }

    private ContentSecuritySources Sources { get; set; } = ContentSecuritySources.None;

    public async Task<IActionResult> OnGetAsync(string token, Guid id, CancellationToken cancellationToken)
    {
        if (await LoadAsync(token, id, cancellationToken) is { } answered)
        {
            return answered;
        }

        var started = await subscriptions.StartCardUpdateAsync(View.Session, token, id, View.Locale, cancellationToken);
        if (started.IsFailure)
        {
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return Page();
        }

        Sources = started.Value.ContentSecurity;
        switch (started.Value.Page)
        {
            case Presentation.Redirect redirect:
                return Redirect(redirect.Url.AbsoluteUri);
            case Presentation.Embed embed:
                Embed = embed;
                return Page();
            default:
                throw new NotSupportedException("A merchant of record shows its own form for a new card.");
        }
    }

    public async Task<IActionResult> OnGetReturnAsync(string token, Guid id, CancellationToken cancellationToken)
    {
        if (await LoadAsync(token, id, cancellationToken) is { } answered)
        {
            return answered;
        }

        return await subscriptions.ReturnAsync(View.Session, id, cancellationToken) ? Done(PortalFlow.PaymentMethodUpdate, "card") : NotFound();
    }

    public CspSources GetCspSources() => CspSources.From(Sources);

    private async Task<IActionResult?> LoadAsync(string token, Guid id, CancellationToken cancellationToken)
    {
        if (await OpenAsync(token, cancellationToken) is { } answered)
        {
            return answered;
        }

        if (!View.Has(PortalFeatures.PaymentMethod) || View.Managed.GetValueOrDefault(id) is not { } managed)
        {
            return NotFound();
        }

        Subscription = managed;
        return null;
    }
}
