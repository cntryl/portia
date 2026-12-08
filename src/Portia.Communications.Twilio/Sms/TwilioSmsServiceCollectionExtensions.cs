namespace Cntryl.Portia.Communications.Twilio;

/// <summary>Configures the Twilio SMS provider.</summary>
public sealed class TwilioSmsBuilder
{
    internal HttpClient? Client { get; private set; }

    internal string? StatusCallbackAddress { get; private set; }

    /// <summary>Sets the HTTP client used to call Twilio. It must not retry requests.</summary>
    /// <param name="client">The HTTP client.</param>
    /// <returns>This builder.</returns>
    public TwilioSmsBuilder UseHttpClient(HttpClient client)
    {
        Client = client ?? throw new ArgumentNullException(nameof(client));
        return this;
    }

    /// <summary>
    ///     Requests status callbacks at the address where the host maps <c>MapTwilioStatusCallbacks</c>.
    ///     HTTPS and loopback HTTP are available by default.
    /// </summary>
    /// <param name="publicAddress">The address Twilio reaches the endpoint at.</param>
    /// <param name="insecureHttpHosts">
    ///     Exact additional host names allowed to use HTTP, matched case-insensitively.
    ///     Use this opt-in for local development or a test container network.
    /// </param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">
    ///     The address is relative, contains a query, fragment or credentials, or uses a scheme
    ///     outside HTTPS and the configured HTTP hosts.
    /// </exception>
    public TwilioSmsBuilder UseStatusCallbacks(Uri publicAddress, IReadOnlyCollection<string>? insecureHttpHosts = null)
    {
        ArgumentNullException.ThrowIfNull(publicAddress);
        StatusCallbackAddress = TwilioStatusCallbacks.Normalize(publicAddress, insecureHttpHosts);
        return this;
    }
}

/// <summary>Registers the Twilio SMS provider.</summary>
public static class TwilioSmsServiceCollectionExtensions
{
    /// <summary>
    ///     Registers <see cref="TwilioSmsSender" /> as the application's <see cref="ISmsSender" />. The
    ///     application registers its <see cref="ITwilioTenantResolver" /> and, to receive status callbacks,
    ///     its <see cref="IDeliveryEventReceiver" />.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="configure">Configures the provider.</param>
    /// <returns>The services.</returns>
    public static IServiceCollection AddTwilioSms(
        this IServiceCollection services,
        Action<TwilioSmsBuilder> configure
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new TwilioSmsBuilder();
        configure(builder);
        var client = builder.Client ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var callbacks = new TwilioStatusCallbackOptions(builder.StatusCallbackAddress);
        services.AddSingleton(callbacks);
        services.AddSingleton<ISmsSender>(provider =>
            new TwilioSmsSender(callbacks, client, provider.GetRequiredService<ITwilioTenantResolver>()));
        return services;
    }
}
