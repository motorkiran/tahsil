using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Tahsil.Application.Checkout;
using Tahsil.Application.MerchantsOfRecord;
using Tahsil.Providers.Abstractions;
using Tahsil.Server.Hosting;
using Tahsil.Server.Ui;

namespace Tahsil.Server.Pages;

/// <summary>
/// The page that a merchant of record's own links open, such as its request for a new card (CHK-38). It is public and
/// knows nothing about who opens it: what is to be paid is named in the address and shown by the provider alone.
/// </summary>
[RunsScripts]
public sealed class PayModel(ProviderPages pages, RequestThrottle throttle, IOptions<MerchantOptions> merchant) : HostedPageModel, IContentSecurityPolicySources
{
    public PaymentLinkView View { get; private set; } = null!;

    public MerchantOptions Merchant => merchant.Value;

    public Presentation.Embed Embed => View.Page as Presentation.Embed ?? throw new NotSupportedException("The payment link page shows a provider's fields only.");

    public async Task<IActionResult> OnGetAsync(Guid connectionId, CancellationToken cancellationToken)
    {
        if (!throttle.TryAcquire(ThrottledAction.HostedPage, HttpContext))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests);
        }

        if (await pages.PaymentLinkPageAsync(connectionId, Locale, cancellationToken) is not { } view)
        {
            return NotFound();
        }

        View = view;
        return Page();
    }

    public CspSources GetCspSources() => View is null ? new CspSources() : CspSources.From(View.ContentSecurity);
}
