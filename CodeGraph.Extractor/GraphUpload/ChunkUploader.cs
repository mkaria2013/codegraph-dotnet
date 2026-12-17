using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace CodeGraph.Extractor.Publish;

/// <summary>
/// Sends chunks to the Forge web trigger. It signs each body and retries on 429, 5xx and network errors.
/// The secret is never printed.
/// </summary>
public sealed class ChunkUploader
{
    public const string SignatureHeader = "x-codegraph-signature";

    private readonly HttpClient _client;
    private readonly byte[] _secret;
    private readonly string _url;
    private readonly Action<string> _log;
    private readonly Func<int, TimeSpan> _wait;

    /// <param name="wait">Returns the wait before retry number n (1, 2, 3). The default is 2, 4 and 8 seconds.</param>
    public ChunkUploader
    (
        HttpClient client,
        string url,
        string secret,
        Action<string> log,
        Func<int, TimeSpan>? wait = null
    )
    {
        _client = client;
        _url = url;
        _secret = Encoding.UTF8.GetBytes(secret);
        _log = log;
        _wait = wait ?? (retry => TimeSpan.FromSeconds(Math.Pow(2, retry)));
    }

    /// <summary>Returns "sha256=" + lowercase hex of HMAC-SHA256(secret, body).</summary>
    public static string Sign(string secret, byte[] body) =>
        "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)).ToLowerInvariant();

    /// <summary>
    /// Uploads all chunks in order. Returns the body of the last server response.
    /// Throws when a chunk fails after all retries or the server rejects it.
    /// </summary>
    public async Task<string> UploadAsync(IReadOnlyList<byte[]> bodies, CancellationToken cancellationToken = default)
    {
        string last = string.Empty;
        for (int index = 0; index < bodies.Count; index++)
        {
            last = await SendWithRetryAsync(bodies[index], index, bodies.Count, cancellationToken);
        }

        return last;
    }

    private async Task<string> SendWithRetryAsync(byte[] body, int index, int total, CancellationToken cancellationToken)
    {
        string signature = "sha256=" + Convert.ToHexString(HMACSHA256.HashData(_secret, body)).ToLowerInvariant();
        const int maxRetries = 3;
        for (int attempt = 0; ; attempt++)
        {
            string failure;
            try
            {
                using HttpRequestMessage request = new(HttpMethod.Post, _url) { Content = new ByteArrayContent(body) };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                request.Headers.TryAddWithoutValidation(SignatureHeader, signature);
                using HttpResponseMessage response = await _client.SendAsync(request, cancellationToken);
                string text = await response.Content.ReadAsStringAsync(cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    _log($"Chunk {index + 1}/{total} sent ({body.Length} bytes): {Shorten(text)}");
                    return text;
                }

                bool retryable = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
                failure = $"HTTP {(int)response.StatusCode}: {Shorten(text)}";
                if (!retryable)
                {
                    throw new UploadRejectedException($"Chunk {index + 1}/{total} was rejected. {failure}");
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                failure = exception.GetType().Name + ": " + exception.Message;
            }

            if (attempt >= maxRetries)
            {
                throw new UploadRejectedException($"Chunk {index + 1}/{total} failed after {maxRetries} retries. {failure}");
            }

            TimeSpan delay = _wait(attempt + 1);
            _log($"Chunk {index + 1}/{total} failed ({failure}). Retry {attempt + 1} of {maxRetries} in {delay.TotalSeconds:0} s.");
            await Task.Delay(delay, cancellationToken);
        }
    }

    private static string Shorten(string text) => text.Length <= 300 ? text : text[..300] + "...";
}

public sealed class UploadRejectedException(string message) : Exception(message);
