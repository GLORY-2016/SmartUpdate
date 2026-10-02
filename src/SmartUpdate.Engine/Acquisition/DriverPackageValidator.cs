using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using SmartUpdate.Engine.Inventory;
using SmartUpdate.Engine.Matching;

namespace SmartUpdate.Engine.Acquisition;

public sealed class DriverPackageValidator
{
    private readonly IPackageSignatureVerifier _signatureVerifier;
    public DriverPackageValidator(IPackageSignatureVerifier? signatureVerifier = null) =>
        _signatureVerifier = signatureVerifier ?? new WinVerifyTrustPackageSignatureVerifier();

    public async Task<PackageValidationResult> ValidateAsync(
        string packagePath, PackageValidationOptions options,
        PackageValidationContext? context = null, CancellationToken cancellationToken = default)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(packagePath);
            if (!info.Exists) return Invalid("Package staging file does not exist.");
            if (info.Length > options.MaximumPackageSizeBytes)
                return Invalid("Package exceeds the configured maximum size.", info.Length);

            var hash = await HashAsync(packagePath, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(options.ExpectedSha256) &&
                !NormalizeHash(options.ExpectedSha256).Equals(hash, StringComparison.OrdinalIgnoreCase))
                return Invalid("Package SHA-256 does not match the expected hash.", info.Length, hash);

            var identity = await DetectIdentityAsync(packagePath, cancellationToken).ConfigureAwait(false);
            if (identity.Kind == PackageIdentityKind.Unknown && !options.AllowUnknownPackageIdentity)
                return Invalid("Package type could not be identified.", info.Length, hash, identity.Kind);
            if (identity.Kind == PackageIdentityKind.Archive)
                ValidateArchive(packagePath, errors);
            if (errors.Count > 0)
                return Invalid(errors, info.Length, hash, identity.Kind);

            var metadata = identity.Kind == PackageIdentityKind.Inf
                ? await ReadInfMetadataAsync(packagePath, cancellationToken).ConfigureAwait(false)
                : identity.Kind == PackageIdentityKind.Archive
                    ? await ReadArchiveMetadataAsync(packagePath, cancellationToken).ConfigureAwait(false)
                : PackageMetadata.Empty;
            warnings.AddRange(metadata.Warnings);
            if (context is not null)
            {
                CheckConsistency(context.Candidate, metadata, errors);
                var packageCandidate = context.Candidate with
                {
                    InfName = metadata.InfName ?? context.Candidate.InfName,
                    Provider = metadata.Provider ?? context.Candidate.Provider,
                    Version = metadata.Version ?? context.Candidate.Version,
                    Architecture = metadata.Architecture ?? context.Candidate.Architecture,
                    OsVersion = metadata.OsVersion ?? context.Candidate.OsVersion,
                    OsBuild = metadata.OsBuild ?? context.Candidate.OsBuild,
                    HardwareIds = metadata.HardwareIds.Count > 0
                        ? metadata.HardwareIds : context.Candidate.HardwareIds
                };
                var match = DriverMatchingEngine.Evaluate(context.Device, packageCandidate);
                if (match.Compatibility != CompatibilityStatus.Compatible)
                    errors.Add($"Package hardware/platform validation is {match.Compatibility}.");
                if (errors.Count > 0)
                    return Invalid(errors, info.Length, hash, identity.Kind, metadata, match);
                var verification = await VerifySignatureAsync(packagePath, identity.Kind, cancellationToken)
                    .ConfigureAwait(false);
                if (options.RequirePackageSignature && verification.Status != PackageSignatureStatus.Signed)
                    return Invalid(verification.Status == PackageSignatureStatus.Unsigned
                        ? "Package signature is invalid." : "Package signature could not be established; validation is fail-closed.",
                        info.Length, hash, identity.Kind, metadata, match, verification.Status);
                return Valid(packagePath, info.Length, hash, identity.Kind, metadata, match,
                    verification.Status, warnings, verification.SignerSubject);
            }

            async Task<PackageSignatureVerification> VerifySignatureAsync(
                string packagePath, PackageIdentityKind identity, CancellationToken cancellationToken)
            {
                if (_signatureVerifier is IDetailedPackageSignatureVerifier detailed)
                {
                    try
                    {
                        return await detailed.VerifyDetailedAsync(packagePath, identity, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception exception)
                    {
                        return new(PackageSignatureStatus.Unknown, FailureReason: exception.Message);
                    }
                }

                try
                {
                    return new(await _signatureVerifier.VerifyAsync(packagePath, identity, cancellationToken)
                        .ConfigureAwait(false));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception exception)
                {
                    return new(PackageSignatureStatus.Unknown, FailureReason: exception.Message);
                }
            }

            var packageVerification = await VerifySignatureAsync(packagePath, identity.Kind, cancellationToken)
                .ConfigureAwait(false);
            if (options.RequirePackageSignature && packageVerification.Status != PackageSignatureStatus.Signed)
                return Invalid("Package signature could not be established; validation is fail-closed.",
                    info.Length, hash, identity.Kind, metadata, null, packageVerification.Status);
            return Valid(packagePath, info.Length, hash, identity.Kind, metadata, null,
                packageVerification.Status, warnings, packageVerification.SignerSubject);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(PackageValidationStatus.Cancelled, PackageIdentityKind.Unknown, PackageSignatureStatus.NotChecked,
                string.Empty, 0, null, PackageMetadata.Empty, new[] { "Package validation was cancelled." },
                Array.Empty<string>(), null);
        }
        catch (InvalidDataException exception)
        {
            return Invalid(exception.Message);
        }
    }

    private static async Task<string> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
    }

    private static async Task<(PackageIdentityKind Kind, string? Extension)> DetectIdentityAsync(
        string path, CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(path);
        await using var stream = File.OpenRead(path);
        var header = new byte[4];
        var read = await stream.ReadAsync(header, cancellationToken);
        if (read >= 2 && header[0] == (byte)'M' && header[1] == (byte)'Z')
            return (PackageIdentityKind.Executable, extension);
        if (read >= 2 && header[0] == (byte)'P' && header[1] == (byte)'K')
            return (PackageIdentityKind.Archive, extension);
        if (string.Equals(extension, ".inf", StringComparison.OrdinalIgnoreCase))
            return (PackageIdentityKind.Inf, extension);
        return (PackageIdentityKind.Unknown, extension);
    }

    private static void ValidateArchive(string path, ICollection<string> errors)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                if (name.StartsWith("/", StringComparison.Ordinal) ||
                    Path.IsPathRooted(name) || name.Split('/').Any(part => part == "..") ||
                    !seen.Add(name))
                    errors.Add($"Archive contains unsafe or duplicate entry '{entry.FullName}'.");
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException)
        {
            errors.Add("Archive is not a valid ZIP package.");
        }
    }

    private static async Task<PackageMetadata> ReadInfMetadataAsync(string path, CancellationToken cancellationToken)
    {
        return ParseInfMetadata(await File.ReadAllLinesAsync(path, Encoding.UTF8, cancellationToken)
            .ConfigureAwait(false), Path.GetFileName(path));
    }

    private static async Task<PackageMetadata> ReadArchiveMetadataAsync(
        string path, CancellationToken cancellationToken)
    {
        using var archive = ZipFile.OpenRead(path);
        var inf = archive.Entries.FirstOrDefault(entry =>
            entry.FullName.EndsWith(".inf", StringComparison.OrdinalIgnoreCase));
        if (inf is null) return PackageMetadata.Empty;
        await using var stream = inf.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        return ParseInfMetadata(text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None),
            Path.GetFileName(inf.FullName));
    }

    private static PackageMetadata ParseInfMetadata(IReadOnlyList<string> lines, string infName)
    {
        string? section = null, provider = null, version = null, architecture = null, os = null, build = null,
            packageIdentity = null;
        var ids = new List<NormalizedHardwareId>();
        var warnings = new List<string>();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';')) continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1];
                continue;
            }
            var pair = line.Split('=', 2);
            if (pair.Length != 2) continue;
            var key = pair[0].Trim();
            var value = pair[1].Trim().Trim('"');
            if (key.Equals("Provider", StringComparison.OrdinalIgnoreCase)) provider = value;
            else if (key.Equals("DriverVer", StringComparison.OrdinalIgnoreCase))
                version = value.Contains(',', StringComparison.Ordinal) ? value[(value.IndexOf(',') + 1)..].Trim() : value;
            else if (key.Equals("CatalogFile", StringComparison.OrdinalIgnoreCase))
                packageIdentity = value;
            else if (key.Equals("Manufacturer", StringComparison.OrdinalIgnoreCase))
                warnings.Add($"INF manufacturer section '{value}' was recorded.");
            else if ((key.Equals("TargetOS", StringComparison.OrdinalIgnoreCase) ||
                      key.Equals("TargetOSVersion", StringComparison.OrdinalIgnoreCase)) && value.Length > 0)
                os = value;
            else if (key.Equals("Architecture", StringComparison.OrdinalIgnoreCase)) architecture = value;
            else if (key.Equals("Build", StringComparison.OrdinalIgnoreCase)) build = value;
            else if (section?.Contains("Manufacturer", StringComparison.OrdinalIgnoreCase) == true &&
                     (value.Contains("PCI\\", StringComparison.OrdinalIgnoreCase) ||
                      value.Contains("USB\\", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var token in value.Split(new[] { ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                    try { ids.Add(InventoryNormalizer.ParseHardwareId(token)); } catch (ArgumentException) { }
            }
        }
        return new PackageMetadata(infName, provider, version, architecture, os, build,
            ids.DistinctBy(id => id.Raw, StringComparer.OrdinalIgnoreCase).ToArray(), packageIdentity, warnings);
    }

    private static void CheckConsistency(DriverCandidate candidate, PackageMetadata metadata, ICollection<string> errors)
    {
        if (!string.IsNullOrWhiteSpace(candidate.InfName) && !string.IsNullOrWhiteSpace(metadata.InfName) &&
            !Path.GetFileName(candidate.InfName).Equals(metadata.InfName, StringComparison.OrdinalIgnoreCase))
            errors.Add("Package INF name does not match candidate metadata.");
        if (!string.IsNullOrWhiteSpace(candidate.Provider) && !string.IsNullOrWhiteSpace(metadata.Provider) &&
            !candidate.Provider.Equals(metadata.Provider, StringComparison.OrdinalIgnoreCase))
            errors.Add("Package provider does not match candidate metadata.");
        if (!string.IsNullOrWhiteSpace(candidate.Version) && !string.IsNullOrWhiteSpace(metadata.Version) &&
            !candidate.Version.Equals(metadata.Version, StringComparison.OrdinalIgnoreCase))
            errors.Add("Package driver version does not match candidate metadata.");
        if (!string.IsNullOrWhiteSpace(candidate.PackageIdentity) &&
            !string.IsNullOrWhiteSpace(metadata.PackageIdentity) &&
            !candidate.PackageIdentity.Equals(metadata.PackageIdentity, StringComparison.OrdinalIgnoreCase))
            errors.Add("Package identity does not match candidate metadata.");
    }

    private static string NormalizeHash(string value) => value.Trim().Replace("-", string.Empty);
    private static PackageValidationResult Valid(string path, long size, string hash, PackageIdentityKind identity,
        PackageMetadata metadata, DriverMatch? match, PackageSignatureStatus signature,
        IReadOnlyList<string> warnings, string? signerSubject = null) =>
        new(PackageValidationStatus.Valid, identity, signature, hash, size, path, metadata,
            Array.Empty<string>(), warnings, match) { SignerSubject = signerSubject };
    private static PackageValidationResult Invalid(string error, long size = 0, string hash = "",
        PackageIdentityKind identity = PackageIdentityKind.Unknown, PackageMetadata? metadata = null,
        DriverMatch? match = null, PackageSignatureStatus signature = PackageSignatureStatus.NotChecked) =>
        Invalid(new[] { error }, size, hash, identity, metadata, match, signature);
    private static PackageValidationResult Invalid(IReadOnlyList<string> errors, long size, string hash,
        PackageIdentityKind identity, PackageMetadata? metadata = null, DriverMatch? match = null,
        PackageSignatureStatus signature = PackageSignatureStatus.NotChecked) =>
        new(PackageValidationStatus.Invalid, identity, signature, hash, size, null,
            metadata ?? PackageMetadata.Empty, errors, Array.Empty<string>(), match);
}

public sealed record PackageValidationOptions(
    long MaximumPackageSizeBytes = 512L * 1024 * 1024,
    string? ExpectedSha256 = null,
    bool RequirePackageSignature = true,
    bool AllowUnknownPackageIdentity = false);
