using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SmartUpdate.Engine.Acquisition;

public interface IWinVerifyTrustApi
{
    int Verify(string filePath);
}

internal sealed class WinVerifyTrustApi : IWinVerifyTrustApi
{
    private static Guid GenericVerifyAction = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    public int Verify(string filePath) => Verify(filePath, out _);

    public int Verify(string filePath, out string? publisher)
    {
        publisher = null;
        if (!OperatingSystem.IsWindows())
            return unchecked((int)0x80004001);
        using var fileInfo = new WinTrustFileInfo(filePath);
        var data = new WinTrustData(fileInfo) { dwStateAction = 1 };
        try
        {
            var status = WinVerifyTrust(new IntPtr(-1), ref GenericVerifyAction, data);
            if (status != 0 || data.hWVTStateData == IntPtr.Zero) return status;
            var provider = WTHelperProvDataFromStateData(data.hWVTStateData);
            var signer = provider == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
            var leaf = signer == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvCertFromChain(signer, 0);
            if (leaf != IntPtr.Zero)
            {
                // CRYPT_PROVIDER_CERT begins with DWORD cbStruct followed by aligned PCCERT_CONTEXT.
                var context = Marshal.ReadIntPtr(leaf, IntPtr.Size);
                if (context != IntPtr.Zero)
                {
                    using var cert = new X509Certificate2(context);
                    publisher = cert.GetNameInfo(X509NameType.SimpleName, false);
                }
            }
            return status;
        }
        finally
        {
            data.dwStateAction = 2;
            WinVerifyTrust(new IntPtr(-1), ref GenericVerifyAction, data);
            data.Dispose();
        }
    }

    [DllImport("wintrust.dll")]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);
    [DllImport("wintrust.dll")]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint index, bool counterSigner, uint counterIndex);
    [DllImport("wintrust.dll")]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint index);
    [DllImport("wintrust.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WinVerifyTrust(
        IntPtr hwnd, ref Guid actionId, [In, Out] WinTrustData data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private sealed class WinTrustFileInfo : IDisposable
    {
        public int cbStruct = Marshal.SizeOf<WinTrustFileInfo>();
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;

        public WinTrustFileInfo(string path) =>
            pcwszFilePath = Marshal.StringToCoTaskMemUni(path);
        public void Dispose() => Marshal.FreeCoTaskMem(pcwszFilePath);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private sealed class WinTrustData : IDisposable
    {
        public int cbStruct = Marshal.SizeOf<WinTrustData>();
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public int dwUIChoice = 2;
        public int fdwRevocationChecks;
        public int dwUnionChoice = 1;
        public IntPtr pFile;
        public int dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public int dwProvFlags = 0x00000080; // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT
        public int dwUIContext;

        public WinTrustData(WinTrustFileInfo fileInfo)
        {
            pFile = Marshal.AllocCoTaskMem(Marshal.SizeOf<WinTrustFileInfo>());
            Marshal.StructureToPtr(fileInfo, pFile, false);
        }

        public void Dispose()
        {
            if (pFile != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(pFile);
                pFile = IntPtr.Zero;
            }
        }
    }
}

public sealed class WinVerifyTrustPackageSignatureVerifier :
    IPackageSignatureVerifier, IDetailedPackageSignatureVerifier
{
    private readonly IWinVerifyTrustApi _trust;

    public WinVerifyTrustPackageSignatureVerifier(IWinVerifyTrustApi? trust = null) =>
        _trust = trust ?? new WinVerifyTrustApi();

    public async Task<PackageSignatureStatus> VerifyAsync(
        string packagePath, PackageIdentityKind identity, CancellationToken cancellationToken = default) =>
        (await VerifyDetailedAsync(packagePath, identity, cancellationToken).ConfigureAwait(false)).Status;

    public async Task<PackageSignatureVerification> VerifyDetailedAsync(
        string packagePath, PackageIdentityKind identity, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = await ResolveCatalogAsync(packagePath, identity, cancellationToken).ConfigureAwait(false);
            if (target is null)
                return new(PackageSignatureStatus.Unsigned, FailureReason: "INF does not reference a usable catalog.");
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (target.InfPath is not null && OperatingSystem.IsWindows() &&
                    !SetupVerifyInfFile(target.InfPath, null, Path.GetFileName(target.CatalogPath), 0))
                    return new(PackageSignatureStatus.Unsigned,
                        FailureReason: "The catalog does not cover the referenced INF or its file hashes.");
                var trustResult = _trust.Verify(target.CatalogPath);
                if (trustResult != 0)
                    return new(PackageSignatureStatus.Unsigned,
                        FailureReason: $"WinVerifyTrust failed with 0x{trustResult:X8}.");
                var subject = ReadSignerSubject(target.CatalogPath);
                if (string.IsNullOrWhiteSpace(subject))
                    return new(PackageSignatureStatus.Unknown,
                        FailureReason: "Catalog signature was valid but signer identity was unavailable.");
                return new(PackageSignatureStatus.Signed, subject);
            }
            finally
            {
                target.Dispose();
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            return new(PackageSignatureStatus.Unknown, FailureReason: exception.Message);
        }
    }

    private static string? ReadSignerSubject(string path)
    {
        using var certificate = X509CertificateLoader.LoadCertificateFromFile(path);
        return certificate.Subject;
    }

    private static async Task<CatalogTarget?> ResolveCatalogAsync(
        string packagePath, PackageIdentityKind identity, CancellationToken cancellationToken)
    {
        if (identity == PackageIdentityKind.Inf)
        {
            var catalogName = FindCatalogName(await File.ReadAllLinesAsync(
                packagePath, Encoding.UTF8, cancellationToken).ConfigureAwait(false));
            if (catalogName is null) return null;
            var directCatalogPath = Path.Combine(Path.GetDirectoryName(packagePath)!, catalogName);
            if (File.Exists(directCatalogPath))
                return new CatalogTarget(directCatalogPath, null, packagePath);
            if (OperatingSystem.IsWindows())
            {
                var catRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    "System32", "CatRoot");
                if (Directory.Exists(catRoot))
                {
                    var catalog = Directory.EnumerateFiles(catRoot, Path.GetFileName(catalogName), SearchOption.AllDirectories)
                        .FirstOrDefault();
                    if (catalog is not null)
                        return new CatalogTarget(catalog, null, packagePath);
                }
            }
            return null;
        }

        if (identity != PackageIdentityKind.Archive) return null;
        using var archive = ZipFile.OpenRead(packagePath);
        var inf = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith(".inf", StringComparison.OrdinalIgnoreCase));
        if (inf is null) return null;
        using var infReader = new StreamReader(inf.Open(), Encoding.UTF8, true);
        var archiveCatalogName = FindCatalogName((await infReader.ReadToEndAsync(cancellationToken)
            .ConfigureAwait(false)).Split(new[] { "\r\n", "\n" }, StringSplitOptions.None));
        if (archiveCatalogName is null) return null;
        var archiveCatalog = archive.Entries.FirstOrDefault(e =>
            Path.GetFileName(e.FullName).Equals(Path.GetFileName(archiveCatalogName), StringComparison.OrdinalIgnoreCase));
        if (archiveCatalog is null) return null;
        var directory = Path.Combine(Path.GetTempPath(), "SmartUpdate-signature-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var catalogPath = Path.Combine(directory, Path.GetFileName(archiveCatalog.FullName));
        var infPath = Path.Combine(directory, Path.GetFileName(inf.FullName));
        await using (var infSource = inf.Open())
        await using (var infDestination = File.Create(infPath))
            await infSource.CopyToAsync(infDestination, cancellationToken).ConfigureAwait(false);
        await using (var source = archiveCatalog.Open())
        await using (var destination = File.Create(catalogPath))
            await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
        return new CatalogTarget(catalogPath, directory, infPath);
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupVerifyInfFile(
        string InfName, string? InfClass, string? CatalogFileName, uint Flags);

    private static string? FindCatalogName(IEnumerable<string> lines)
    {
        foreach (var raw in lines)
        {
            var pair = raw.Split('=', 2);
            if (pair.Length == 2 && pair[0].Trim().Equals("CatalogFile", StringComparison.OrdinalIgnoreCase))
            {
                var value = pair[1].Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(value) && !Path.IsPathRooted(value) &&
                    !value.Contains("..", StringComparison.Ordinal))
                    return value;
            }
        }
        return null;
    }

    private sealed class CatalogTarget : IDisposable
    {
        public CatalogTarget(string catalogPath, string? temporaryDirectory, string? infPath)
        {
            CatalogPath = catalogPath;
            TemporaryDirectory = temporaryDirectory;
            InfPath = infPath;
        }
        public string CatalogPath { get; }
        private string? TemporaryDirectory { get; }
        public string? InfPath { get; }
        public void Dispose()
        {
            if (TemporaryDirectory is not null)
                try { Directory.Delete(TemporaryDirectory, true); } catch { }
        }
    }
}
