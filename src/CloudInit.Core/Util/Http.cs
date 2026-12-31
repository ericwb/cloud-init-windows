using System.Text;

namespace CloudInit.Util;

public sealed record HttpResult(int Status, byte[] Body, string? Error = null)
{
    public bool Ok => Status is >= 200 and < 300;
    public string Text => Encoding.UTF8.GetString(Body);
}

public interface IHttp
{
    HttpResult Send(string method, string url, IDictionary<string, string>? headers = null, byte[]? body = null,
        TimeSpan? timeout = null);
}

public static class HttpExtensions
{
    public static HttpResult Get(this IHttp http, string url, IDictionary<string, string>? headers = null,
        TimeSpan? timeout = null) => http.Send("GET", url, headers, null, timeout);

    /// <summary>Retries on connection failure and 5xx/429; returns the last result.</summary>
    public static HttpResult GetWithRetry(this IHttp http, string url, IDictionary<string, string>? headers = null,
        int tries = 3, TimeSpan? timeout = null, TimeSpan? delay = null)
    {
        HttpResult r = new(0, Array.Empty<byte>(), "not attempted");
        for (var i = 0; i < tries; i++)
        {
            r = http.Get(url, headers, timeout);
            if (r.Status != 0 && r.Status < 500 && r.Status != 429) return r;
            if (i + 1 < tries) Thread.Sleep(delay ?? TimeSpan.FromSeconds(1));
        }
        return r;
    }
}

public sealed class DefaultHttp : IHttp, IDisposable
{
    // Metadata services are link-local and must never go through a proxy.
    readonly HttpClient _direct = new(new HttpClientHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
    readonly HttpClient _default = new() { Timeout = Timeout.InfiniteTimeSpan };

    static bool IsMetadataHost(Uri u) =>
        u.Host.StartsWith("169.254.", StringComparison.Ordinal) || u.Host == "metadata.google.internal" ||
        u.Host.Equals("[fd00:ec2::254]", StringComparison.OrdinalIgnoreCase);

    public HttpResult Send(string method, string url, IDictionary<string, string>? headers = null, byte[]? body = null,
        TimeSpan? timeout = null)
    {
        try
        {
            var uri = new Uri(url);
            using var req = new HttpRequestMessage(new HttpMethod(method), uri);
            if (body != null) req.Content = new ByteArrayContent(body);
            if (headers != null)
                foreach (var kv in headers)
                    if (!req.Headers.TryAddWithoutValidation(kv.Key, kv.Value))
                        req.Content?.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
            var client = IsMetadataHost(uri) ? _direct : _default;
            using var resp = client.Send(req, HttpCompletionOption.ResponseContentRead, cts.Token);
            using var ms = new MemoryStream();
            resp.Content.ReadAsStream(cts.Token).CopyTo(ms);
            return new HttpResult((int)resp.StatusCode, ms.ToArray());
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or UriFormatException or IOException)
        {
            return new HttpResult(0, Array.Empty<byte>(), e.Message);
        }
    }

    public void Dispose() { _direct.Dispose(); _default.Dispose(); }
}
