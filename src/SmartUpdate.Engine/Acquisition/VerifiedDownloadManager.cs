using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace SmartUpdate.Engine.Acquisition;

public sealed record DownloadProgress(long Received, long? Total, int Attempt);
public sealed record DownloadReceipt(string Path, string Sha256, string Publisher, long Size);
public sealed record VendorPackage(string Label, Uri Url, string? Sha256, string? RuntimeArchitecture = null)
{
    public static VendorPackage VisualCpp(string architecture)
    {
        if (architecture is not ("x86" or "x64")) throw new ArgumentOutOfRangeException(nameof(architecture));
        return new($"Visual C++ v14 ({architecture})",
            new Uri($"https://aka.ms/vc14/vc_redist.{architecture}.exe"), null, architecture);
    }
}

/// <summary>Stages one selected vendor package. No process execution or DLL replacement.</summary>
public sealed class VerifiedDownloadManager
{
    private readonly string _folder;
    private readonly HttpPackageDownloadTransport _transport;
    private readonly Func<string, VendorPackage, string> _verify;
    private readonly long _maxBytes;
    private static readonly HttpClient SharedClient = new(new HttpClientHandler { AllowAutoRedirect = false });
    private static readonly TrustedSourcePolicy Microsoft = new([
        TrustedSource.Exact("Microsoft", "aka.ms", "download.visualstudio.microsoft.com", "download.microsoft.com")]);
    private static readonly TrustedSourcePolicy Lenovo = new([TrustedSource.Exact("Lenovo", "download.lenovo.com")]);

    public VerifiedDownloadManager(string folder, bool runtime, HttpClient? client = null,
        Func<string, VendorPackage, string>? verifier = null, long? sizeLimit = null)
    {
        _folder = folder;
        _transport = new HttpPackageDownloadTransport(client ?? SharedClient, runtime ? Microsoft : Lenovo);
        _verify = verifier ?? VerifyPublisher;
        _maxBytes = sizeLimit ?? (runtime ? 64L * 1024 * 1024 : 4L * 1024 * 1024 * 1024);
    }

    public async Task<DownloadReceipt> DownloadAsync(VendorPackage package, bool confirmed,
        IProgress<DownloadProgress>? progress, CancellationToken token)
    {
        if (!confirmed || !Allowed(package)) throw new InvalidOperationException("Select and confirm a supported vendor package.");
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_folder);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(package.Url.AbsoluteUri + "|" + package.Sha256)));
        var partial = Path.Combine(_folder, key + ".part");
        var marker = partial + ".etag";
        var destination = Path.Combine(_folder, Path.GetFileName(package.Url.LocalPath));
        using var session = new FileStream(partial + ".lock", FileMode.OpenOrCreate, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        foreach (var file in new[] { partial, marker })
            if (new FileInfo(file).LinkTarget is not null) throw new IOException("Linked staging files are not supported.");

        for (var attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await TransferAsync(package, partial, marker, attempt, progress, token).ConfigureAwait(false);
                string hash, publisher;
                long size;
                await using (var stream = File.Open(partial, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    size = stream.Length;
                    hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
                    if (package.Sha256 is { } expected && !expected.Equals(hash, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Package SHA-256 does not match the vendor catalog.");
                    publisher = _verify(partial, package);
                }
                token.ThrowIfCancellationRequested();
                File.Delete(marker);
                if (File.Exists(destination))
                    destination = Path.Combine(_folder, $"{Path.GetFileNameWithoutExtension(destination)}-{Guid.NewGuid():N}.exe");
                File.Move(partial, destination);
                return new(destination, hash, publisher, size);
            }
            catch (Exception ex) when (ex is InvalidDataException or CryptographicException)
            {
                File.Delete(partial);
                File.Delete(marker);
                throw;
            }
            catch (HttpRequestException ex) when (attempt < 3 && ex.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                File.Delete(partial);
                File.Delete(marker);
            }
            catch (Exception ex) when (attempt < 3 && !token.IsCancellationRequested &&
                (ex is OperationCanceledException or HttpIOException or EndOfStreamException ||
                 ex is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or
                    HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded } ||
                 ex is HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or
                    HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError }))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), token).ConfigureAwait(false);
            }
        }
    }

    private static bool Allowed(VendorPackage package)
    {
        if (package.RuntimeArchitecture is { } arch)
            return arch is "x64" or "x86" && package.Url == VendorPackage.VisualCpp(arch).Url;
        return package.Sha256 is { Length: 64 } sha && sha.All(Uri.IsHexDigit) &&
            TrustedSourceValidator.TryValidate(package.Url, Lenovo, out _, out _) &&
            package.Url.AbsolutePath.StartsWith("/pccbbs/", StringComparison.OrdinalIgnoreCase) &&
            System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(package.Url.LocalPath),
                @"\A[a-zA-Z0-9_-][a-zA-Z0-9_.-]{0,175}\.[Ee][Xx][Ee]\z");
    }

    private async Task TransferAsync(VendorPackage package, string partial, string marker, int attempt,
        IProgress<DownloadProgress>? progress, CancellationToken token)
    {
        var offset = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        EntityTagHeaderValue? tag = null;
        if (offset > 0 && File.Exists(marker) && new FileInfo(marker).Length < 512)
            EntityTagHeaderValue.TryParse(await File.ReadAllTextAsync(marker, token).ConfigureAwait(false), out tag);
        if (tag is not { IsWeak: false } || tag.Tag == "*") tag = null;
        if ((tag is null && package.Sha256 is null) || offset >= _maxBytes) offset = 0;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        idle.CancelAfter(TimeSpan.FromSeconds(60));
        using var response = await _transport.OpenAsync(package.Url, offset, tag, idle.Token).ConfigureAwait(false);
        var headers = response.Content.Headers;
        var length = headers.ContentLength;
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = headers.ContentRange;
            if (offset == 0 || range?.Unit != "bytes" || range.From != offset || range.Length is null ||
                range.To != range.Length - 1 || length is not null && length != range.Length - offset ||
                tag is not null && !tag.Equals(response.Headers.ETag))
                throw new InvalidDataException("Unexpected resume response. Discarded partial package.");
            length = range.Length;
        }
        else if (response.StatusCode == HttpStatusCode.OK) offset = 0;
        else throw new InvalidDataException("Unexpected download response.");
        if (length > _maxBytes || headers.ContentEncoding.Count != 0)
            throw new InvalidDataException("Unsupported encoding or package size.");
        await using var source = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
        await using var output = new FileStream(partial, offset > 0 ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (response.Headers.ETag is { IsWeak: false } newTag)
            await File.WriteAllTextAsync(marker, newTag.ToString(), token).ConfigureAwait(false);
        else File.Delete(marker);
        var buffer = new byte[128 * 1024];
        var tick = Stopwatch.StartNew();
        progress?.Report(new(offset, length, attempt));
        while (true)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(60));
            var count = await source.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
            if (count == 0) break;
            offset += count;
            if (offset > _maxBytes || offset > length)
                throw new InvalidDataException("Download exceeded the allowed length.");
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            if (tick.ElapsedMilliseconds >= 150)
            {
                progress?.Report(new(offset, length, attempt));
                tick.Restart();
            }
        }
        if (offset == 0 || offset < length) throw new EndOfStreamException("Download was interrupted.");
        progress?.Report(new(offset, length, attempt));
    }

    public static string VerifyPublisher(string path, VendorPackage package)
    {
        if (new WinVerifyTrustApi().Verify(path, out var name) != 0)
            throw new InvalidDataException("Windows could not verify the Authenticode signature.");
        if (package.RuntimeArchitecture is { } arch)
        {
            var product = FileVersionInfo.GetVersionInfo(path).ProductName ?? "";
            if (name != "Microsoft Corporation" || !product.Contains("Visual C++", StringComparison.OrdinalIgnoreCase)
                || !product.Contains(arch, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The Microsoft runtime publisher or architecture did not match.");
        }
        else if (name is not ("Lenovo" or "Lenovo (United States) Inc." or "Lenovo (Beijing) Limited" or "Lenovo Group Limited"))
            throw new InvalidDataException("Unexpected Lenovo package publisher.");
        return name;
    }
}
