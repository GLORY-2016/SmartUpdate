using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using SmartUpdate.Engine.Acquisition;
using SmartUpdate.Engine.Applications;
using SmartUpdate.Engine.Installation;
using Xunit;

namespace SmartUpdate.Engine.Tests;

public sealed class DownloadManagerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("SmartUpdateTests-").FullName;
    private static readonly VendorPackage Runtime = VendorPackage.VisualCpp("x64");
    private static readonly byte[] Data = [5, 4, 3, 2, 1];
    private static HttpResponseMessage Bytes(byte[] bytes, bool partial = false)
    {
        var response = new HttpResponseMessage(partial ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
        { Content = new ByteArrayContent(bytes) };
        response.Headers.ETag = new EntityTagHeaderValue("\"file1\"");
        return response;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedTransferResumesOrReplacesPartialWhenServerIgnoresRange(bool supportsRange)
    {
        var count = 0;
        using var client = new HttpClient(new Handler(request =>
        {
            if (++count == 1)
            {
                var first = Bytes(Data[..2]);
                first.Content.Headers.ContentLength = Data.Length;
                return first;
            }
            Assert.Equal("bytes=2-", request.Headers.Range?.ToString());
            Assert.Equal("\"file1\"", request.Headers.IfRange?.ToString());
            if (!supportsRange) return Bytes(Data);
            var resume = Bytes(Data[2..], true);
            resume.Content.Headers.ContentRange = new ContentRangeHeaderValue(2, 4, 5);
            return resume;
        }));
        var result = await new VerifiedDownloadManager(_folder, true, client, (_, _) => "test signer")
            .DownloadAsync(Runtime, true, null, default);
        Assert.Equal(2, count);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Data)), result.Sha256);
        Assert.Equal(Data, File.ReadAllBytes(result.Path));
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task InvalidRangeAndUntrustedRedirectCannotBecomeExecutables()
    {
        using var client = new HttpClient(new Handler(_ => Bytes(Data, true)));
        var manager = new VerifiedDownloadManager(_folder, true, client, (_, _) => "fixture");
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.DownloadAsync(Runtime, true, null, default));
        var count = 0;
        using var redirect = new HttpClient(new Handler(_ =>
        {
            count++;
            return new HttpResponseMessage(HttpStatusCode.Redirect)
                { Headers = { Location = new Uri("https://untrusted.example/package") } };
        }));
        manager = new VerifiedDownloadManager(_folder, true, redirect, (_, _) => "fixture");
        await Assert.ThrowsAsync<HttpRequestException>(() => manager.DownloadAsync(Runtime, true, null, default));
        Assert.Equal(1, count);
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task TamperedCatalogHashBlockedBeforeVerifyingSignature()
    {
        var pack = new VendorPackage("Test", new("https://download.lenovo.com/pccbbs/mobiles/test.exe"), new string('0', 64));
        using var client = new HttpClient(new Handler(_ => Bytes(Data)));
        await Assert.ThrowsAsync<InvalidDataException>(() => new VerifiedDownloadManager(_folder, false, client,
            (_, _) => throw new InvalidOperationException()).DownloadAsync(pack, true, null, default));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task NativeTrustRejectsUnsignedContentAndChecksTheActualPublisher()
    {
        using var client = new HttpClient(new Handler(_ => Bytes(Data)));
        var manager = new VerifiedDownloadManager(_folder, true, client);
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.DownloadAsync(Runtime, true, null, default));
        Assert.Empty(Directory.GetFiles(_folder));
        var exe = Environment.ProcessPath!;
        // Even a signed test host must not pass as a Visual C++ redistributable.
        Assert.Throws<InvalidDataException>(() => VerifiedDownloadManager.VerifyPublisher(exe, Runtime));
    }

    [Fact]
    public async Task SizeLimitAndCancellationPreventRelease()
    {
        using var client = new HttpClient(new Handler(_ => Bytes(Data)));
        var manager = new VerifiedDownloadManager(_folder, true, client, (_, _) => "test", 3);
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.DownloadAsync(Runtime, true, null, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            manager.DownloadAsync(Runtime, true, null, new CancellationToken(true)));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task NoMaintenanceOrDownloadWithoutConsent()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new VerifiedDownloadManager(_folder, true).DownloadAsync(Runtime, false, null, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WinGetPackageActions.DownloadAsync("Example.Tool", "2.0", false, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WinGetPackageActions.RepairAsync("Example.Tool", false, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ProcessWindowsUpdateWorkerClient().DownloadAsync(Guid.NewGuid(), 1, false));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Theory]
    [InlineData("--all")]
    [InlineData("Microsoft.Test --force")]
    [InlineData("Foo…")]
    [InlineData("anything/else")]
    public void InvalidPackageIdentifiersAreRejected(string name) => Assert.False(WinGetPackageActions.ValidId(name));

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(send(request));
    }
    public void Dispose() => Directory.Delete(_folder, true);
}
