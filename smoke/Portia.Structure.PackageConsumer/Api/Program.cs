using System;
using System.Linq;
using System.Net.Http;
using Amazon;
using Amazon.KeyManagementService;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.SecretsManager;
using Amazon.SimpleEmailV2;
using Azure.Storage;
using Azure.Storage.Blobs;
using Cntryl.Portia;
using Cntryl.Portia.Communications;
using Cntryl.Portia.Communications.Aws;
using Cntryl.Portia.Communications.Azure;
using Cntryl.Portia.Communications.Twilio;
using Cntryl.Portia.DataProtection;
using Cntryl.Portia.DataProtection.Aws;
using Cntryl.Portia.Secrets;
using Cntryl.Portia.Secrets.Aws;
using Cntryl.Portia.Storage;
using Cntryl.Portia.Storage.Aws;
using Cntryl.Portia.Storage.Azure;
using Cntryl.Portia.Storage.Gcp;
using Google.Apis.Auth.OAuth2;
using Google.Cloud.Storage.V1;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;

// Arrange
var credentials = new AnonymousAWSCredentials();
var region = RegionEndpoint.USEast1;
using var mail = new AmazonSimpleEmailServiceV2Client(credentials,
    new AmazonSimpleEmailServiceV2Config { RegionEndpoint = region, MaxErrorRetry = 0 });
using var s3 = new AmazonS3Client(credentials, region);
using var secrets = new AmazonSecretsManagerClient(credentials, region);
using var kms = new AmazonKeyManagementServiceClient(credentials, region);
using var sms = new HttpClient();
using var gcs = StorageClient.Create(GoogleCredential.FromAccessToken("fixture-token"));
var signer = UrlSigner.FromBlobSigner(UrlSigner.HmacBlobSigner.Create("fixture-access", "fixture-key"));
var fixtureKey = Convert.ToBase64String("portia-packed-smoke-fixture-only"u8);
var blob = new BlobServiceClient(new Uri("https://fixture.blob.example.invalid"),
    new StorageSharedKeyCredential("fixture", fixtureKey));

var builder = Host.CreateApplicationBuilder();
var services = builder.Services;
_ = ApiComposition.Compose(services);
var tenants = new InfrastructureFixture();
_ = services.AddSingleton<IAwsMailTenantResolver>(tenants)
    .AddSingleton<IAzureMailTenantResolver>(tenants)
    .AddSingleton<ITwilioTenantResolver>(tenants)
    .AddSingleton<IDeliveryEventReceiver>(tenants)
    .AddSingleton<IObjectStorageTenantResolver>(tenants);
_ = services.AddDataProtection().UseEphemeralDataProtectionProvider();
_ = services.AddAwsMail(options => options.UseClient(mail))
    .AddAzureMail(options => options.UseConnectionString($"endpoint=https://mail.example.invalid;accesskey={fixtureKey}"))
    .AddTwilioSms(options => options.UseHttpClient(sms))
    .AddAwsObjectStorage(options => options.UseClient(s3))
    .AddAzureObjectStorage(options => options.UseClient(blob))
    .AddGcpObjectStorage(options => options.UseClient(gcs).UseSigner(signer))
    .AddAwsSecrets(options => options.UseClient(secrets))
    .AddAwsDataProtection(options => options.UseClients(secrets, kms)
        .UseKeyRing("arn:aws:secretsmanager:us-east-1:000000000000:secret:packed-fixture-AbCdEf",
            "arn:aws:kms:us-east-1:000000000000:key/01234567-89ab-4cde-8fab-0123456789ab", "packed-fixture"))
    .AddSingleton<IRequestActorValidator>(new JwtRequestActorValidator(new TokenValidationParameters
    {
        ValidIssuer = "https://issuer.example.invalid",
        ValidAudience = "shop-api",
        IssuerSigningKey = new SymmetricSecurityKey("portia-packed-smoke-fixture-only"u8.ToArray())
    }));

// Act
// Provider startup and operations run in their qualification suites.
using var host = builder.Build();
var provider = host.Services;
var mailTypes = provider.GetServices<IMailSender>().Select(sender => sender.GetType()).ToArray();
var smsSender = provider.GetServices<ISmsSender>().Single();
var storageTypes = provider.GetServices<IObjectStorage>().Select(storage => storage.GetType()).ToArray();
var secretReader = provider.GetServices<ISecretReader>().Single();
var protector = provider.GetServices<IPayloadProtector>().Single();
var hasher = provider.GetServices<IKeyedHasher>().Single();
var ring = provider.GetServices<IDataProtectionKeyRing>().Single();
var validator = provider.GetServices<IRequestActorValidator>().Single();
_ = provider.GetRequiredService<AwsMailEventIngester>();

// Assert
if (!mailTypes.SequenceEqual([typeof(AwsMailSender), typeof(AzureMailSender)]) ||
    smsSender is not TwilioSmsSender ||
    !storageTypes.SequenceEqual([typeof(AwsObjectStorage), typeof(AzureObjectStorage), typeof(GcpObjectStorage)]) ||
    secretReader is not AwsSecretReader ||
    ring.GetType().Assembly != typeof(AwsDataProtectionServiceCollectionExtensions).Assembly ||
    protector.GetType().Assembly != typeof(PortiaDataProtectionServiceCollectionExtensions).Assembly ||
    hasher.GetType().Assembly != typeof(PortiaDataProtectionServiceCollectionExtensions).Assembly ||
    validator is not JwtRequestActorValidator)
{
    throw new InvalidOperationException("The packed application did not resolve its configured infrastructure providers.");
}

Console.WriteLine("Packed Portia infrastructure providers resolved through the application host.");
