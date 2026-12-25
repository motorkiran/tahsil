namespace Tahsil.Server.Hosting;

/// <summary>Reads the bodies of public endpoints, whose senders are only known once the whole body is verified (SEC-4).</summary>
internal static class RequestBodies
{
    /// <summary>
    /// The body, or <see langword="null"/> when it is larger than <paramref name="limit"/> bytes. It stops reading at the
    /// limit, whatever length the request claims.
    /// </summary>
    public static async Task<byte[]?> ReadAtMostAsync(this HttpRequest request, int limit, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
