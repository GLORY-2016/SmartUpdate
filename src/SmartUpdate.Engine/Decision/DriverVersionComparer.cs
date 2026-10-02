namespace SmartUpdate.Engine.Decision;

public static class DriverVersionComparer
{
    public static VersionRelationship Compare(string? installed, string? candidate)
    {
        if (!Version.TryParse(installed?.Trim(), out var installedVersion) ||
            !Version.TryParse(candidate?.Trim(), out var candidateVersion))
            return VersionRelationship.Unknown;
        return candidateVersion.CompareTo(installedVersion) switch
        {
            0 => VersionRelationship.SameVersion,
            > 0 => VersionRelationship.NewerVersion,
            _ => VersionRelationship.OlderVersion
        };
    }
}
