namespace SmartUpdate.Engine.Matching;

public interface IDriverCandidateSource
{
    IReadOnlyList<DriverCandidate> GetCandidates(DeviceIdentity device);
}
