namespace Cntryl.Portia;

sealed class NewerEventSchemaVersionException(string eventName, int version, int latestReadableVersion)
    : InvalidOperationException(
        $"Event '{eventName}' schema version {version} is newer than the highest readable version {latestReadableVersion} on this host.")
{
    public string EventName { get; } = eventName;
    public int Version { get; } = version;
    public int LatestReadableVersion { get; } = latestReadableVersion;
}
