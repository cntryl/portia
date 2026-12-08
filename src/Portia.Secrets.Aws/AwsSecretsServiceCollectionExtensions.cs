using System;
using Amazon.SecretsManager;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Secrets.Aws;

/// <summary>Configures the AWS Secrets Manager provider.</summary>
public sealed class AwsSecretsBuilder
{
    internal IAmazonSecretsManager? Client { get; private set; }

    /// <summary>Sets the Secrets Manager client used by the reader. The host owns its lifetime.</summary>
    /// <param name="client">The Secrets Manager client.</param>
    /// <returns>This builder.</returns>
    public AwsSecretsBuilder UseClient(IAmazonSecretsManager client)
    {
        Client = client ?? throw new ArgumentNullException(nameof(client));
        return this;
    }
}

/// <summary>Registers the AWS Secrets Manager provider in a .NET host.</summary>
public static class AwsSecretsServiceCollectionExtensions
{
    /// <summary>Registers a secret reader using the configured Secrets Manager client.</summary>
    /// <param name="services">The services.</param>
    /// <param name="configure">Configures the provider; it must set the Secrets Manager client.</param>
    /// <returns>The services.</returns>
    /// <exception cref="InvalidOperationException">No Secrets Manager client was configured.</exception>
    public static IServiceCollection AddAwsSecrets(this IServiceCollection services, Action<AwsSecretsBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new AwsSecretsBuilder();
        configure(builder);
        var client = builder.Client
                     ?? throw new InvalidOperationException("An IAmazonSecretsManager client must be configured.");
        return services.AddSingleton<ISecretReader>(new AwsSecretReader(client));
    }
}
