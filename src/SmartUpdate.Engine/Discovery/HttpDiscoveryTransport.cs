namespace SmartUpdate.Engine.Discovery;

public sealed class HttpDiscoveryTransport
{
    private readonly HttpClient _client;

    public HttpDiscoveryTransport(HttpClient client)
    {
        _client = client;
        _client.Timeout = TimeSpan.FromSeconds(15);
    }

    public async Task<string> GetStringAsync(Uri uri, CancellationToken cancellationToken)
    {
        if (uri.Scheme is not ("https" or "http"))
            throw new ArgumentException("Only HTTP(S) discovery URLs are supported.", nameof(uri));
        using var response = await _client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > 2_000_000)
            throw new InvalidDataException("Discovery response exceeds the maximum supported size.");
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }
}
