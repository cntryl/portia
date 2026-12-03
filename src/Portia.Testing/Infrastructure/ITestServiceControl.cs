namespace Cntryl.Portia.Testing;

/// <summary>Controls a test-owned service without transferring its ownership to the caller.</summary>
public interface ITestServiceControl
{
    /// <summary>Restarts one named test service and waits for its protocol to become ready.</summary>
    /// <param name="service">The service name supplied by the fixture provider.</param>
    /// <param name="ct">Cancels the restart.</param>
    /// <remarks>Restarting interrupts active connections and does not establish a business outcome.
    /// Only a provider's explicitly persistent profile promises to retain its data.</remarks>
    ValueTask RestartAsync(string service, CancellationToken ct = default);
}
