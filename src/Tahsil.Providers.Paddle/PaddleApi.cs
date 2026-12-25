using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Tahsil.Providers.Abstractions;

namespace Tahsil.Providers.Paddle;

/// <summary>What Paddle answered (PDL-2): <c>data</c> and <c>meta</c>, or an error's code and text, or nothing.</summary>
internal sealed record PaddleAnswer
{
    /// <summary>The HTTP status; zero when there was no answer.</summary>
    public int Status { get; init; }

    public JsonElement Data { get; init; }

    public JsonElement Meta { get; init; }

    public string? Code { get; init; }

    public string? Detail { get; init; }

    public TimeSpan? RetryAfter { get; init; }

    public bool Succeeded => Status is >= 200 and < 300 && Data.ValueKind is JsonValueKind.Object or JsonValueKind.Array;

    /// <summary>
    /// Whether a call that changes something may have done so (PDL-3): no answer, a server error, or one that cannot be
    /// read. A refused call, or one over the rate limit, did nothing.
    /// </summary>
    public bool Uncertain => Status == 0 || (Status is >= 200 and < 300 && !Succeeded) || (Status >= 500 && Code is not ("subscription_payment_provider_unavailable" or "service_unavailable"));

    public bool Unavailable => Status is 0 or 429 or >= 500 || (Status is >= 200 and < 300 && !Succeeded);

    /// <summary>What the operator reads: Paddle's text and code, and when to try again.</summary>
    public string Message
    {
        get
        {
            var text = Status == 0
                ? "Paddle did not answer."
                : Detail is null && Code is null ? $"Paddle answered with status {Status}." : Code is null ? Detail! : $"{Detail ?? "Paddle refused the request."} ({Code})";
            return RetryAfter is { } wait ? $"{text} Try again in {(int)Math.Ceiling(wait.TotalSeconds)} seconds." : text;
        }
    }
}

/// <summary>Paddle's API over <see cref="ProviderHttp"/>: one request, no retries, the environment's own address (PDL-2, PDL-3).</summary>
internal static partial class PaddleApi
{
    public const string ApiKey = "apiKey";

    /// <summary>Changes that charge the customer at once take Paddle longer.</summary>
    public static readonly TimeSpan ChargeTimeout = TimeSpan.FromSeconds(60);

    private const int MaxPages = 40;

    private static readonly Uri Live = new("https://api.paddle.com");
    private static readonly Uri Sandbox = new("https://sandbox-api.paddle.com");

    /// <summary>Beyond the usual names: signed links, card holders and customer portal tokens in Paddle's answers.</summary>
    private static readonly IReadOnlySet<string> Redacted = Redaction.With(
        "cardholder_name", "url", "update_payment_method", "cancel", "customer_auth_token", "first_line", "second_line", "postal_code", "tax_identifier", "company_number");

    public static Task<PaddleAnswer> GetAsync(ProviderContext context, string path, CancellationToken cancellationToken) =>
        SendAsync(context, HttpMethod.Get, path, null, ProviderHttp.LookupTimeout, cancellationToken);

    public static Task<PaddleAnswer> PostAsync(ProviderContext context, string path, JsonObject? body, CancellationToken cancellationToken, TimeSpan? timeout = null) =>
        SendAsync(context, HttpMethod.Post, path, body, timeout ?? ProviderHttp.ChangeTimeout, cancellationToken);

    public static Task<PaddleAnswer> PatchAsync(ProviderContext context, string path, JsonObject body, CancellationToken cancellationToken, TimeSpan? timeout = null) =>
        SendAsync(context, HttpMethod.Patch, path, body, timeout ?? ProviderHttp.ChangeTimeout, cancellationToken);

    /// <summary>All pages of a list, or the first answer that failed. Paddle's next page starts after the last ID of this one.</summary>
    public static async Task<(IReadOnlyList<JsonElement> Items, PaddleAnswer? Failure)> ListAsync(ProviderContext context, string path, CancellationToken cancellationToken)
    {
        var items = new List<JsonElement>();
        string? after = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var answer = await GetAsync(context, after is null ? path : $"{path}&after={Uri.EscapeDataString(after)}", cancellationToken);
            if (!answer.Succeeded)
            {
                return ([], answer);
            }

            items.AddRange(answer.Data.EnumerateArray());
            if (answer.Meta.BooleanAt("pagination", "has_more") != true || items.Count == 0 || items[^1].TextAt("id") is not { } last || last == after)
            {
                return (items, null);
            }

            after = last;
        }

        LogTooManyPages(context.Logger, path.Split('?')[0], MaxPages);
        return (items, null);
    }

    private static async Task<PaddleAnswer> SendAsync(
        ProviderContext context, HttpMethod method, string path, JsonObject? body, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(context.Environment == ProviderEnvironment.Production ? Live : Sandbox, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.Credential(ApiKey));
        request.Headers.Add("Paddle-Version", "1");
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        var result = await ProviderHttp.SendAsync(context, request, timeout, cancellationToken, Redacted);
        if (result.Response is not { } response)
        {
            return new PaddleAnswer();
        }

        using var document = LenientJson.TryParse(response.Body);
        var root = document?.RootElement ?? default;
        var answer = new PaddleAnswer
        {
            Status = response.Status,
            Data = root.PropertyAt("data")?.Clone() ?? default,
            Meta = root.PropertyAt("meta")?.Clone() ?? default,
            Code = root.TextAt("error", "code"),
            Detail = root.TextAt("error", "detail"),
            RetryAfter = response.Status == 429 ? response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(60) : null,
        };
        if (!answer.Succeeded)
        {
            LogFailure(context.Logger, method, path.Split('?')[0], response.Status, answer.Code, answer.Meta.ValueKind == JsonValueKind.Object ? answer.Meta.TextAt("request_id") : null);
        }

        return answer;
    }

    [LoggerMessage(LogLevel.Warning, "Paddle answered {Method} {Path} with {Status} {Code}; request {RequestId}")]
    private static partial void LogFailure(ILogger logger, HttpMethod method, string path, int status, string? code, string? requestId);

    [LoggerMessage(LogLevel.Warning, "Paddle's list {Path} has more than {Pages} pages; the rest was not read")]
    private static partial void LogTooManyPages(ILogger logger, string path, int pages);
}
