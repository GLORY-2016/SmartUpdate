using System.Net;
using System.Net.Http;

namespace SmartUpdate.Engine.Acquisition;

public sealed class HttpPackageDownloadTransport : IPackageDownloadTransport
{
    private readonly HttpClient _client;
    private readonly TrustedSourcePolicy _trustedSources;
    private readonly int _maximumRedirects;

    public HttpPackageDownloadTransport(
        HttpClient? client = null,
        TrustedSourcePolicy? trustedSources = null,
        int maximumRedirects = 5)
    {
        if (maximumRedirects < 0)
            throw new ArgumentOutOfRangeException(nameof(maximumRedirects));
        _client = client ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromMinutes(5)
        };
        _trustedSources = trustedSources ?? TrustedSourcePolicy.Empty;
        _maximumRedirects = maximumRedirects;
    }

    public async Task<PackageDownloadResponse> DownloadAsync(Uri uri, CancellationToken cancellationToken = default)
    {
        var response = await OpenAsync(uri, 0, null, cancellationToken).ConfigureAwait(false);
        try
        {
            if (response.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException("Unexpected partial package response.");
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new PackageDownloadResponse(new ResponseContentStream(stream, response),
                response.Content.Headers.ContentLength, response.Content.Headers.ContentType?.MediaType);
        }
        catch { response.Dispose(); throw; }
    }

    internal async Task<HttpResponseMessage> OpenAsync(Uri uri, long offset,
        System.Net.Http.Headers.EntityTagHeaderValue? tag, CancellationToken cancellationToken)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = uri;
        for (var hop = 0; ; hop++)
        {
            if (!TrustedSourceValidator.TryValidate(current, _trustedSources, out _, out var error))
                throw new HttpRequestException(error);
            if (!visited.Add(current.AbsoluteUri))
                throw new HttpRequestException("Package source redirect loop detected.");
            if (hop > _maximumRedirects)
                throw new HttpRequestException("Package source exceeded the maximum redirect count.");

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            if (offset > 0)
            {
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(offset, null);
                if (tag is not null) request.Headers.IfRange = new System.Net.Http.Headers.RangeConditionHeaderValue(tag);
            }
            var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (response.RequestMessage?.RequestUri is { } actual && actual != current)
            {
                response.Dispose();
                throw new HttpRequestException("Automatic redirects are not permitted.");
            }
            if (response.StatusCode is >= HttpStatusCode.MovedPermanently and <= HttpStatusCode.PermanentRedirect)
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location is null)
                    throw new HttpRequestException("Package source returned a redirect without a location.");
                current = new Uri(current, location);
                continue;
            }
            if (!response.IsSuccessStatusCode)
            {
                response.Dispose();
                throw new HttpRequestException($"Package source returned {(int)response.StatusCode} {response.ReasonPhrase}.",
                    null, response.StatusCode);
            }
            return response;
        }
    }

    private sealed class ResponseContentStream : Stream
    {
        private readonly Stream _inner;
        private readonly HttpResponseMessage _response;
        public ResponseContentStream(Stream inner, HttpResponseMessage response) =>
            (_inner, _response) = (inner, response);
        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                _response.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

/// <summary>Deterministic transport for tests and local, explicitly supplied fixtures.</summary>
public sealed class InMemoryPackageDownloadTransport : IPackageDownloadTransport
{
    private readonly IReadOnlyDictionary<string, byte[]> _content;
    public InMemoryPackageDownloadTransport(IEnumerable<KeyValuePair<Uri, byte[]>> content) =>
        _content = content.ToDictionary(x => x.Key.AbsoluteUri, x => x.Value,
            StringComparer.OrdinalIgnoreCase);
    public Task<PackageDownloadResponse> DownloadAsync(Uri uri, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_content.TryGetValue(uri.AbsoluteUri, out var bytes))
            throw new HttpRequestException("No deterministic package fixture exists for this URL.");
        return Task.FromResult(new PackageDownloadResponse(new MemoryStream(bytes, writable: false), bytes.Length));
    }
}

public static class TrustedSourceValidator
{
    public static bool TryValidate(Uri? uri, TrustedSourcePolicy policy, out TrustedSource? source, out string error)
    {
        source = null;
        if (uri is null || !uri.IsAbsoluteUri)
        {
            error = "Package URL is missing.";
            return false;
        }
        if (policy.RequireHttps && (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort))
        {
            error = "Package URLs must use HTTPS.";
            return false;
        }
        if (!uri.IsAbsoluteUri || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Fragment) || string.IsNullOrWhiteSpace(uri.Host))
        {
            error = "Package URL is not a safe absolute URL.";
            return false;
        }
        source = policy.Sources.FirstOrDefault(candidate =>
            candidate.Hosts.Any(host => string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase) ||
                (candidate.AllowSubdomains && uri.Host.EndsWith("." + host, StringComparison.OrdinalIgnoreCase))));
        if (source is null)
        {
            error = "Package URL host is not a configured trusted source.";
            return false;
        }
        error = string.Empty;
        return true;
    }
}
