using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;
using Amazon.Runtime;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Cntryl.Portia.DataProtection;
using Cntryl.Portia.DataProtection.Aws;
using Cntryl.Portia.Secrets;
using Cntryl.Portia.Secrets.Aws;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

static class PackedAwsProtection
{
    const string AccessKey = "portia-test";
    const string SecretKey = "portia-local-secret";
    const string RingId = "shop-test";
    const string Purpose = "customer.tax-id";
    static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(2);
    static readonly byte[] Value = "shop-protected-sample-value"u8.ToArray();
    static readonly byte[] Context = "shop/customer-1/tax-id"u8.ToArray();

    internal static async Task VerifyAsync()
    {
        // Arrange
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        var image = Environment.GetEnvironmentVariable("SQRZL_TEST_IMAGE");
        await using var emulator = new ContainerBuilder(string.IsNullOrWhiteSpace(image) ? "ghcr.io/sqrzl/sqrzl:latest" : image)
            .WithEnvironment("SQRZL_ACCESS_KEY_ID", AccessKey)
            .WithEnvironment("SQRZL_SECRET_ACCESS_KEY", SecretKey)
            .WithPortBinding(9000, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(request =>
                request.ForPort(9000).ForStatusCodeMatching(_ => true)))
            .Build();
        await emulator.StartAsync(ct);
        using var provisioning = new Clients(emulator);
        var wrappingKey = (await provisioning.Kms.CreateKeyAsync(new CreateKeyRequest(), ct)).KeyMetadata.Arn;

        var first = await CreateRootAsync(provisioning.Kms, wrappingKey, "protection-1", ct);
        var second = await CreateRootAsync(provisioning.Kms, wrappingKey, "protection-2", ct);
        var foreign = await CreateRootAsync(provisioning.Kms, wrappingKey, "protection-1", ct, contextRing: "shop-other");
        var ringArn = await CreateSecretAsync(provisioning, "shop/test/ring", Manifest(1, "protection-1", first), ct);
        var foreignArn = await CreateSecretAsync(provisioning, "shop/test/ring-wrong-context", Manifest(1, "protection-1", foreign), ct);
        var missingArn = ringArn.Replace("shop/test/ring", "shop/test/absent", StringComparison.Ordinal);

        const string firstApiKey = "shop-fixture-api-key-first";
        const string secondApiKey = "shop-fixture-api-key-second";
        var apiKeyArn = await CreateSecretAsync(provisioning, "shop/test/api-key", firstApiKey, ct);

        var forbidden = new List<string> { firstApiKey, secondApiKey, SecretKey, Encoding.UTF8.GetString(Value) };

        foreach (var root in new[] { first, second, foreign })
        {
            var clear = await UnwrapAsync(provisioning.Kms, wrappingKey, root, root.ContextRing, ct);
            forbidden.AddRange([root.WrappedRoot, Convert.ToBase64String(clear), Convert.ToHexString(clear)]);
            CryptographicOperations.ZeroMemory(clear);
        }

        // Act: one host protects and is gone before another is built.
        byte[] original;

        using (var writer = new RingHost(emulator, ringArn, wrappingKey))
            original = await writer.Protector.ProtectAsync(Value, Purpose, Context, ct);

        using var reader = new RingHost(emulator, ringArn, wrappingKey);
        using (var opened = await reader.Protector.UnprotectAsync(original, Purpose, Context, ct))
        {
            // Assert
            Require(opened.Plaintext.Span.SequenceEqual(Value) && !opened.NeedsRotation &&
                    opened.KeyId == "protection-1" && KeyId(original) == "protection-1",
                "A newly built host did not read the value protected under protection-1.");
        }

        // Act: publish a newer revision with a new active key and let the configured snapshot lifetime pass.
        _ = await PublishAsync(provisioning, ringArn, Manifest(2, "protection-2", first, second), ct);
        await Task.Delay(CacheLifetime + TimeSpan.FromMilliseconds(250), ct);
        var rotated = await reader.Protector.ProtectAsync(Value, Purpose, Context, ct);

        // Assert
        Require(KeyId(rotated) == "protection-2", $"The host still writes under {KeyId(rotated)} after the cache lifetime.");

        using (var retained = await reader.Protector.UnprotectAsync(original, Purpose, Context, ct))
        {
            Require(retained.Plaintext.Span.SequenceEqual(Value) && retained.NeedsRotation && retained.KeyId == "protection-1",
                "The value under the retained key was not readable and marked for rotation.");
        }

        // Act: retire the old key.
        _ = await PublishAsync(provisioning, ringArn, Manifest(3, "protection-2", second), ct);
        await Task.Delay(CacheLifetime + TimeSpan.FromMilliseconds(250), ct);
        var retired = await FailureAsync(async () =>
        {
            using var _ = await reader.Protector.UnprotectAsync(original, Purpose, Context, ct);
        });

        // Assert
        Require(retired is CryptographicException and not DataProtectionKeyUnavailableException &&
                retired.Message == "The data protection artifact is invalid.",
            $"A retired key was not refused as an invalid artifact: {retired?.GetType().Name ?? "no failure"}.");
        reader.RequireRedacted(retired!, forbidden);

        using (var current = await reader.Protector.UnprotectAsync(rotated, Purpose, Context, ct))
            Require(current.Plaintext.Span.SequenceEqual(Value), "The value under the active key stopped being readable.");

        // Act: read a secret, rotate it, and read it again through one host.
        using var secrets = new SecretHost(emulator);
        using var before = await secrets.Reader.ReadCurrentAsync(apiKeyArn, ct);
        var version = await PublishAsync(provisioning, apiKeyArn, secondApiKey, ct);
        using var after = await secrets.Reader.ReadCurrentAsync(apiKeyArn, ct);

        // Assert
        Require(before.Bytes.Span.SequenceEqual(Encoding.UTF8.GetBytes(firstApiKey)) &&
                after.Bytes.Span.SequenceEqual(Encoding.UTF8.GetBytes(secondApiKey)) &&
                after.VersionId == version && before.VersionId != after.VersionId,
            "The secret reader did not return the current value before and after rotation.");

        // Act: a root wrapped under another ring's context, then a secret that does not exist.
        using var mismatched = new RingHost(emulator, foreignArn, wrappingKey);
        var wrongContext = await FailureAsync(async () => await mismatched.Protector.ProtectAsync(Value, Purpose, Context, ct));
        using var absent = new RingHost(emulator, missingArn, wrappingKey);
        var missingRing = await FailureAsync(async () => await absent.Protector.ProtectAsync(Value, Purpose, Context, ct));
        var missingSecret = await FailureAsync(async () =>
        {
            using var _ = await secrets.Reader.ReadCurrentAsync(missingArn, ct);
        });

        // Assert
        mismatched.RequireUnavailable(wrongContext, forbidden);
        absent.RequireUnavailable(missingRing, forbidden);
        secrets.RequireUnavailable(missingSecret, forbidden);

        // Act: the provider goes away under a host that has already used it, and under a new one.
        await emulator.StopAsync(ct);
        await Task.Delay(CacheLifetime + TimeSpan.FromMilliseconds(250), ct);
        var expiredWrite = await FailureAsync(async () => await reader.Protector.ProtectAsync(Value, Purpose, Context, ct));
        var expiredRead = await FailureAsync(async () =>
        {
            using var _ = await reader.Protector.UnprotectAsync(rotated, Purpose, Context, ct);
        });
        using var late = new RingHost(provisioning.Url, ringArn, wrappingKey);
        var lateWrite = await FailureAsync(async () => await late.Protector.ProtectAsync(Value, Purpose, Context, ct));
        var lostSecret = await FailureAsync(async () =>
        {
            using var _ = await secrets.Reader.ReadCurrentAsync(apiKeyArn, ct);
        });

        // Assert
        reader.RequireUnavailable(expiredWrite, forbidden);
        reader.RequireUnavailable(expiredRead, forbidden);
        late.RequireUnavailable(lateWrite, forbidden);
        secrets.RequireUnavailable(lostSecret, forbidden);

        Console.WriteLine("Packed AWS secrets reader and data protection key ring passed.");
    }

    static async Task<Root> CreateRootAsync(
        AmazonKeyManagementServiceClient kms,
        string wrappingKey,
        string keyId,
        CancellationToken ct,
        string contextRing = RingId
    )
    {
        var generated = await kms.GenerateDataKeyWithoutPlaintextAsync(new GenerateDataKeyWithoutPlaintextRequest
        {
            KeyId = wrappingKey,
            NumberOfBytes = 32,
            EncryptionContext = EncryptionContext(contextRing, keyId),
        }, ct);
        return new Root(keyId, Convert.ToBase64String(generated.CiphertextBlob.ToArray()), contextRing);
    }

    static async Task<byte[]> UnwrapAsync(
        AmazonKeyManagementServiceClient kms,
        string wrappingKey,
        Root root,
        string ring,
        CancellationToken ct
    )
    {
        using var ciphertext = new MemoryStream(Convert.FromBase64String(root.WrappedRoot));
        var response = await kms.DecryptAsync(new DecryptRequest
        {
            KeyId = wrappingKey,
            CiphertextBlob = ciphertext,
            EncryptionContext = EncryptionContext(ring, root.KeyId),
        }, ct);
        return response.Plaintext.ToArray();
    }

    static Dictionary<string, string> EncryptionContext(string ring, string keyId) => new()
    {
        ["portia:ring"] = ring,
        ["portia:key"] = keyId,
        ["portia:role"] = "protection",
    };

    static string Manifest(long revision, string activeKeyId, params Root[] roots) => JsonSerializer.Serialize(new
    {
        version = 1,
        ringId = RingId,
        revision,
        activeKeyId,
        keys = roots.Select(root => new { keyId = root.KeyId, role = "protection", wrappedRoot = root.WrappedRoot }).ToArray(),
    });

    static async Task<string> CreateSecretAsync(Clients provisioning, string name, string value, CancellationToken ct) =>
        (await provisioning.Secrets.CreateSecretAsync(new CreateSecretRequest { Name = name, SecretString = value }, ct)).ARN;

    static async Task<string> PublishAsync(Clients provisioning, string secretArn, string value, CancellationToken ct) =>
        (await provisioning.Secrets.PutSecretValueAsync(
            new PutSecretValueRequest { SecretId = secretArn, SecretString = value }, ct)).VersionId;

    // The artifact header is "PDP", version, kind, key ID length, then the ASCII key ID.
    static string KeyId(byte[] artifact) => Encoding.ASCII.GetString(artifact, 6, artifact[5]);

    static async Task<Exception?> FailureAsync(Func<Task> operation)
    {
        try
        {
            await operation();
            return null;
        }
        catch (Exception failure)
        {
            return failure;
        }
    }

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    sealed record Root(string KeyId, string WrappedRoot, string ContextRing);

    sealed class Clients : IDisposable
    {
        public Clients(IContainer emulator)
            : this(new UriBuilder("http", emulator.Hostname, emulator.GetMappedPublicPort(9000)).Uri.ToString())
        {
        }

        public Clients(string url)
        {
            Url = url;
            var credentials = new BasicAWSCredentials(AccessKey, SecretKey);
            Secrets = new AmazonSecretsManagerClient(credentials, new AmazonSecretsManagerConfig
            { ServiceURL = url, AuthenticationRegion = "us-east-1", MaxErrorRetry = 0 });
            Kms = new AmazonKeyManagementServiceClient(credentials, new AmazonKeyManagementServiceConfig
            { ServiceURL = url, AuthenticationRegion = "us-east-1", MaxErrorRetry = 0 });
        }

        public string Url { get; }
        public AmazonSecretsManagerClient Secrets { get; }
        public AmazonKeyManagementServiceClient Kms { get; }

        public void Dispose()
        {
            Secrets.Dispose();
            Kms.Dispose();
        }
    }

    // A host with its own SDK clients, so nothing but the provider is shared between hosts.
    abstract class AwsHost : IDisposable
    {
        readonly CapturedLog _log = new();
        readonly Clients _clients;
        IHost? _host;

        protected AwsHost(Clients clients) => _clients = clients;

        protected IServiceProvider Services => _host!.Services;

        protected void Build(Action<IServiceCollection, Clients> register)
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Trace).AddProvider(_log);
            register(builder.Services, _clients);
            _host = builder.Build();
        }

        public void RequireUnavailable(Exception? failure, List<string> forbidden)
        {
            var expected = this is SecretHost
                ? failure is SecretUnavailableException { Message: "The current secret is unavailable.", InnerException: null }
                : failure is DataProtectionKeyUnavailableException
                { Message: "The data protection key ring is unavailable.", InnerException: null };
            Require(expected, $"Unexpected provider failure: {failure?.GetType().Name ?? "no failure"}.");
            RequireRedacted(failure!, forbidden);
        }

        // Logs the failure the way an application would, then searches everything the host logged.
        public void RequireRedacted(Exception failure, List<string> forbidden)
        {
            Services.GetRequiredService<ILoggerFactory>().CreateLogger("Shop").Log(LogLevel.Error, default,
                failure.Message, failure, static (message, error) => $"{message} {error}");
            var logged = _log.Text;
            Require(logged.Contains(failure.Message, StringComparison.Ordinal), "The host log captured nothing.");
            // Report the position only, so a leak is not repeated in this process's own output.
            var leaked = forbidden.FindIndex(value => logged.Contains(value, StringComparison.OrdinalIgnoreCase));
            Require(leaked < 0, $"The log of a failure contains protected material (forbidden entry {leaked}).");
        }

        public void Dispose()
        {
            _host?.Dispose();
            _clients.Dispose();
            _log.Dispose();
        }
    }

    sealed class RingHost : AwsHost
    {
        public RingHost(IContainer emulator, string secretArn, string wrappingKey)
            : this(new Clients(emulator), secretArn, wrappingKey)
        {
        }

        public RingHost(string url, string secretArn, string wrappingKey)
            : this(new Clients(url), secretArn, wrappingKey)
        {
        }

        RingHost(Clients clients, string secretArn, string wrappingKey)
            : base(clients) =>
            Build((services, aws) => services.AddAwsDataProtection(builder => builder
                .UseClients(aws.Secrets, aws.Kms)
                .UseKeyRing(secretArn, wrappingKey, RingId)
                .UseCacheLifetime(CacheLifetime)));

        public IPayloadProtector Protector => Services.GetRequiredService<IPayloadProtector>();
    }

    sealed class SecretHost : AwsHost
    {
        public SecretHost(IContainer emulator)
            : base(new Clients(emulator)) =>
            Build((services, aws) => services.AddAwsSecrets(builder => builder.UseClient(aws.Secrets)));

        public ISecretReader Reader => Services.GetRequiredService<ISecretReader>();
    }

    sealed class CapturedLog : ILoggerProvider, ILogger
    {
        readonly ConcurrentQueue<string> _entries = new();

        public string Text => string.Join('\n', _entries);

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) =>
            _entries.Enqueue($"{formatter(state, exception)} {exception}");

        public void Dispose()
        {
        }
    }
}
