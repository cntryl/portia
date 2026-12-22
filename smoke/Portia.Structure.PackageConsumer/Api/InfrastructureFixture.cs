using System;
using System.Threading;
using System.Threading.Tasks;
using Cntryl.Portia.Communications;
using Cntryl.Portia.Communications.Aws;
using Cntryl.Portia.Communications.Azure;
using Cntryl.Portia.Communications.Twilio;
using Cntryl.Portia.Storage;

namespace Cntryl.Portia;

sealed class InfrastructureFixture : IAwsMailTenantResolver, IAzureMailTenantResolver, ITwilioTenantResolver,
    IObjectStorageTenantResolver, IDeliveryEventReceiver
{
    ValueTask<AwsMailIdentity> IAwsMailTenantResolver.ResolveAsync(TenantId tenantId, CancellationToken ct) =>
        ValueTask.FromResult(new AwsMailIdentity("sender@example.invalid"));

    ValueTask<AzureMailIdentity> IAzureMailTenantResolver.ResolveAsync(TenantId tenantId, CancellationToken ct) =>
        ValueTask.FromResult(new AzureMailIdentity("sender@example.invalid"));

    ValueTask<TwilioTenant> ITwilioTenantResolver.ResolveAsync(TenantId tenantId, CancellationToken ct) =>
        ValueTask.FromResult(new TwilioTenant("ACfixture", "SKfixture", "fixture-secret", "+15555550123"));

    ValueTask<ObjectStorageLocation> IObjectStorageTenantResolver.ResolveAsync(TenantId tenantId, CancellationToken ct) =>
        ValueTask.FromResult(new ObjectStorageLocation("fixture-bucket", "fixture-encryption"));

    public string GetObjectKey(TenantId tenantId, ObjectDigest expected) => $"objects/{tenantId.Value}/{expected.Sha256}";

    public string GetUploadKey(TenantId tenantId, Uuid uploadId) => $"uploads/{tenantId.Value}/{uploadId:N}";

    public ValueTask ReceiveAsync(DeliveryEvent deliveryEvent, CancellationToken ct = default) =>
        throw new InvalidOperationException("Provider delivery is outside the registration smoke.");
}
