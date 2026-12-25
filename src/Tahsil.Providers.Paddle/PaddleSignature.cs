using System.Globalization;
using System.Text;
using Tahsil.Providers.Abstractions;

namespace Tahsil.Providers.Paddle;

/// <summary>
/// Verifies <c>Paddle-Signature: ts={seconds};h1={signature}</c> (PDL-21): the hex HMAC-SHA256 of <c>"{ts}:{raw body}"</c>
/// keyed with the destination's secret, matched in constant time against each <c>h1</c> (there are two while a secret is
/// rotated), within five minutes.
/// </summary>
internal static class PaddleSignature
{
    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    public static bool IsValid(string? header, byte[] body, string secret, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(header))
        {
            return false;
        }

        string? timestamp = null;
        var signatures = new List<string>();
        foreach (var part in header.Split(';', StringSplitOptions.TrimEntries))
        {
            var pair = part.Split('=', 2);
            if (pair.Length != 2)
            {
                continue;
            }

            if (pair[0] == "ts")
            {
                timestamp = pair[1];
            }
            else if (pair[0] == "h1")
            {
                signatures.Add(pair[1]);
            }
        }

        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || Math.Abs((decimal)now.ToUnixTimeSeconds() - seconds) > (decimal)Tolerance.TotalSeconds)
        {
            return false;
        }

        var signed = Encoding.UTF8.GetBytes($"{timestamp}:").Concat(body).ToArray();
        var expected = Hmac.Compute(HmacAlgorithm.Sha256, Encoding.UTF8.GetBytes(secret), signed);
        return signatures.Any(signature => Hmac.MatchesHex(expected, signature));
    }
}
