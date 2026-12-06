namespace Portia.Accounts.Host.Persistence;

readonly record struct AccountSnapshotKey(CheckpointIdentity Identity, Uuid AccountId);
