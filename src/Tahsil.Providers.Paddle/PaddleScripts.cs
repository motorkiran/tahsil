using System.Text.Json;
using Tahsil.Providers.Abstractions;

namespace Tahsil.Providers.Paddle;

/// <summary>
/// What pages show to open Paddle's checkout over them (PDL-10, PDL-19). Values reach the scripts as JSON, whose encoder
/// escapes everything that could end the script. What the browser reports decides nothing (ADP-7): it only changes what
/// the page says.
/// </summary>
internal static class PaddleScripts
{
    private static readonly Uri Source = new("https://cdn.paddle.com/paddle/v2/paddle.js");

    /// <summary>Opens one transaction and, once it is paid, sends the customer to <paramref name="returnUrl"/>.</summary>
    public static Presentation Checkout(ProviderContext context, string transaction, Uri returnUrl, string locale)
    {
        var texts = Texts.For(locale);
        return Page(context, texts.Opening, texts, $$"""
            var checkout = { transactionId: {{Json(transaction)}}, settings: { displayMode: "overlay", theme: "light", locale: {{Json(texts.Locale)}}, allowLogout: false, showAddDiscounts: false, successUrl: {{Json(returnUrl.AbsoluteUri)}} } };
            function open() { say({{Json(texts.Opening)}}, false); Paddle.Checkout.open(checkout); }
            function on(event) {
              if (event.name === "checkout.loaded") { say("", false); }
              else if (event.name === "checkout.closed") { say(paid ? {{Json(texts.Paid)}} : {{Json(texts.Closed)}}, !paid); }
              else if (event.name === "checkout.completed") { paid = true; say({{Json(texts.Paid)}}, false); }
              else if (event.name === "checkout.error") { say({{Json(texts.Failed)}}, true); }
            }
            button.addEventListener("click", open);
            if (start(on, {})) { open(); }
            """);
    }

    /// <summary>
    /// The page of the account's default payment link: Paddle.js itself opens the transaction that the address names in
    /// <c>_ptxn</c>. Without one there is nothing to pay.
    /// </summary>
    public static Presentation PaymentLink(ProviderContext context, string locale)
    {
        var texts = Texts.For(locale);
        return Page(context, texts.Opening, texts, $$"""
            var named = /^txn_[a-z0-9]+$/.test(new URLSearchParams(location.search).get("_ptxn") || "");
            function on(event) {
              if (event.name === "checkout.loaded") { say("", false); }
              else if (event.name === "checkout.closed") { say(paid ? {{Json(texts.Paid)}} : {{Json(texts.Closed)}}, !paid); }
              else if (event.name === "checkout.completed") { paid = true; say({{Json(texts.Paid)}}, false); }
              else if (event.name === "checkout.error") { say({{Json(texts.Failed)}}, true); }
            }
            button.addEventListener("click", function () { location.reload(); });
            if (!named) { say({{Json(texts.Nothing)}}, false); }
            else { start(on, { checkout: { settings: { displayMode: "overlay", theme: "light", locale: {{Json(texts.Locale)}}, allowLogout: false, showAddDiscounts: false } } }); }
            """);
    }

    /// <summary>
    /// The script waits for the whole page, since Paddle.js comes after it. The button appears when the customer closes
    /// Paddle's window without paying.
    /// </summary>
    private static Presentation.Embed Page(ProviderContext context, string opening, Texts texts, string body)
    {
        var sandbox = context.Environment == ProviderEnvironment.Sandbox;
        var html = $$"""
            <p id="paddle-message" role="status">{{opening}}</p>
            <button type="button" class="button" id="paddle-open" hidden>{{texts.Continue}}</button>
            <noscript><p class="alert alert-error">{{texts.NoScript}}</p></noscript>
            <script nonce="{nonce}">
            document.addEventListener("DOMContentLoaded", function () {
              "use strict";
              var paid = false;
              var message = document.getElementById("paddle-message");
              var button = document.getElementById("paddle-open");
              function say(text, again) { message.textContent = text; message.hidden = text === ""; button.hidden = !again; }
              function start(on, options) {
                if (typeof Paddle === "undefined") { say({{Json(texts.Failed)}}, false); return false; }
                {{(sandbox ? "Paddle.Environment.set(\"sandbox\");" : string.Empty)}}
                Paddle.Initialize(Object.assign({ token: {{Json(context.Setting(PaddleProvider.ClientToken) ?? string.Empty)}}, eventCallback: on }, options));
                return true;
              }
              {{body}}
            });
            </script>
            """;
        return new Presentation.Embed(html, [Source]);
    }

    private static string Json(string value) => JsonSerializer.Serialize(value);

    private sealed record Texts(string Locale, string Opening, string Continue, string Closed, string Paid, string Failed, string Nothing, string NoScript)
    {
        private static readonly Texts English = new(
            "en",
            "Opening Paddle's secure payment window…",
            "Continue to payment",
            "The payment window was closed before the payment was completed.",
            "Your payment was received.",
            "The payment window could not be opened. Please try again later.",
            "There is nothing to pay here. Please use the link in your email.",
            "Paying needs JavaScript. Please turn it on in your browser.");

        private static readonly Texts Turkish = new(
            "tr",
            "Paddle'ın güvenli ödeme penceresi açılıyor…",
            "Ödemeye geç",
            "Ödeme penceresi, ödeme tamamlanmadan kapatıldı.",
            "Ödemeniz alındı.",
            "Ödeme penceresi açılamadı. Lütfen daha sonra tekrar deneyin.",
            "Burada ödenecek bir şey yok. Lütfen e-postanızdaki bağlantıyı kullanın.",
            "Ödeme için JavaScript gerekir. Lütfen tarayıcınızda açın.");

        public static Texts For(string locale) => locale.StartsWith("tr", StringComparison.OrdinalIgnoreCase) ? Turkish : English;
    }
}
