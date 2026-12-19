using System.Text;
using System.Text.RegularExpressions;
using SmartUpdate.Engine.Inventory;

namespace SmartUpdate.Engine.Applications;

public static class ApplicationIdentityNormalizer
{
    public static ApplicationIdentity FromNormalized(NormalizedApplication application)
    {
        var name = NormalizeDisplay(application.ProductName);
        var publisher = NormalizeOptional(application.Publisher);
        var packageId = NormalizeOptional(application.PackageManagerIdentity);
        var canonical = !string.IsNullOrWhiteSpace(packageId)
            ? "id:" + packageId
            : "name:" + NormalizeToken(publisher) + "|" + NormalizeToken(name);
        return new ApplicationIdentity(canonical, name, publisher, packageId,
            NormalizeDisplay(application.Architecture));
    }

    public static ApplicationIdentity FromCandidate(ApplicationCandidate candidate)
    {
        var name = NormalizeDisplay(candidate.Name);
        var publisher = NormalizeOptional(candidate.Publisher);
        var packageId = NormalizeOptional(candidate.PackageManagerId);
        var canonical = !string.IsNullOrWhiteSpace(packageId)
            ? "id:" + packageId
            : "name:" + NormalizeToken(publisher) + "|" + NormalizeToken(name);
        return new ApplicationIdentity(canonical, name, publisher, packageId,
            NormalizeDisplay(candidate.Architecture));
    }

    public static bool HasMatchingDisplayName(NormalizedApplication installed,
        ApplicationCandidate candidate) =>
        InstalledDisplayKey(installed) is { Length: > 0 } key && key == DisplayKey(candidate.Name);

    internal static string DisplayKey(string name) => NormalizeToken(NormalizeDisplay(name));

    internal static string InstalledDisplayKey(NormalizedApplication installed) =>
        NormalizeToken(InstalledDisplayName(installed));

    internal static string InstalledDisplayName(NormalizedApplication installed)
    {
        var installedName = NormalizeDisplay(installed.ProductName);
        installedName = Regex.Replace(installedName,
            @"\s*\((?:x86|x64|arm64|32-bit|64-bit)(?:\s+edition)?\)\s*$", "",
            RegexOptions.IgnoreCase);

        // Uninstall entries commonly append their own version to the display
        // name (for example, "7-Zip 26.02 (x64 edition)"). Remove that suffix
        // only when it agrees with the separately inventoried installed version.
        var versionSuffix = Regex.Match(installedName, @"\s+(\d+(?:\.\d+){0,3})$");
        if (versionSuffix.Success && !string.IsNullOrWhiteSpace(installed.Version) &&
            (installed.Version == versionSuffix.Groups[1].Value ||
             installed.Version.StartsWith(versionSuffix.Groups[1].Value + ".", StringComparison.Ordinal)))
            installedName = installedName[..versionSuffix.Index];

        return installedName;
    }

    public static NormalizedApplication Normalize(RawApplication application)
    {
        var name = NormalizeDisplay(application.Name);
        var publisher = NormalizeOptional(application.Publisher);
        var packageId = NormalizeOptional(application.PackageManagerIdentity);
        var logicalGroup = !string.IsNullOrWhiteSpace(packageId)
            ? "id:" + packageId
            : "name:" + NormalizeToken(publisher) + "|" + NormalizeToken(name);
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(publisher)) missing.Add("Publisher");
        if (string.IsNullOrWhiteSpace(application.Version)) missing.Add("Version");
        if (string.IsNullOrWhiteSpace(application.InstallLocation)) missing.Add("InstallLocation");
        var normalized = new List<string>();
        if (!string.Equals(name, application.Name, StringComparison.Ordinal)) normalized.Add("Name");
        if (!string.Equals(publisher, application.Publisher, StringComparison.Ordinal)) normalized.Add("Publisher");
        if (!string.Equals(application.Version?.Trim(), application.Version, StringComparison.Ordinal))
            normalized.Add("Version");
        return new NormalizedApplication(logicalGroup, name, publisher, application.Version?.Trim(),
            NormalizeDisplay(application.Architecture), NormalizeDisplay(application.RegistryView),
            application.InstallLocation?.Trim(), application.UninstallString?.Trim(),
            NormalizeInstallerType(application.InstallerType), packageId, application.Source,
            new[] { application.RegistryKey }, missing, normalized);
    }

    public static IReadOnlyList<NormalizedApplication> Normalize(IEnumerable<RawApplication> applications)
    {
        return applications.Select(Normalize)
            .GroupBy(application => application.LogicalGroup, StringComparer.OrdinalIgnoreCase)
            .Select(group => SelectRepresentative(group) with
            {
                RawRegistryKeys = group.SelectMany(application => application.RawRegistryKeys)
                    .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(key => key,
                        StringComparer.OrdinalIgnoreCase).ToArray()
            })
            .OrderBy(application => application.LogicalGroup, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static NormalizedApplication SelectRepresentative(
        IEnumerable<NormalizedApplication> applications)
    {
        var ordered = applications.OrderBy(application => application.RegistryView,
            StringComparer.OrdinalIgnoreCase).ToArray();
        var selected = ordered[0];
        foreach (var application in ordered.Skip(1))
        {
            if (ApplicationVersionComparer.TryCompare(selected.Version, application.Version,
                    out var comparison) && comparison < 0)
                selected = application;
        }
        return selected;
    }

    public static ApplicationInstallerType ParseInstallerType(string? value) =>
        value?.Trim().ToUpperInvariant() switch
        {
            "MSI" or "MSIEXEC" => ApplicationInstallerType.Msi,
            "MSIX" or "APPX" => ApplicationInstallerType.Msix,
            "ZIP" or "7Z" or "TAR" or "ARCHIVE" => ApplicationInstallerType.Archive,
            "EXE" or "EXECUTABLE" => ApplicationInstallerType.Exe,
            _ => ApplicationInstallerType.Unknown
        };

    private static string? NormalizeInstallerType(string? value) =>
        ParseInstallerType(value) switch
        {
            ApplicationInstallerType.Msi => "MSI",
            ApplicationInstallerType.Msix => "MSIX",
            ApplicationInstallerType.Archive => "Archive",
            ApplicationInstallerType.Exe => "EXE",
            _ => null
        };

    private static string NormalizeDisplay(string? value) =>
        Regex.Replace((value ?? string.Empty).Normalize(NormalizationForm.FormKC).Trim(), @"\s+", " ");
    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : NormalizeDisplay(value);
    private static string NormalizeToken(string? value) =>
        Regex.Replace((value ?? string.Empty).ToUpperInvariant(), @"[^\p{L}\p{Nd}+#]+", string.Empty);
}

public sealed class ApplicationInventoryAdapter : IApplicationInventory
{
    private readonly Func<CancellationToken, Task<SystemInventory>> _collector;
    public ApplicationInventoryAdapter(Func<CancellationToken, Task<SystemInventory>> collector) =>
        _collector = collector;

    public async Task<NormalizedApplication?> FindAsync(ApplicationIdentity identity,
        CancellationToken cancellationToken = default)
    {
        var inventory = await _collector(cancellationToken).ConfigureAwait(false);
        return inventory.NormalizedInventory.Applications.FirstOrDefault(application =>
            string.Equals(ApplicationIdentityNormalizer.FromNormalized(application).CanonicalId,
                identity.CanonicalId, StringComparison.OrdinalIgnoreCase));
    }

    public static ApplicationInventoryAdapter FromCollector(IInventoryCollector collector) =>
        new(collector.CollectAsync);
}
