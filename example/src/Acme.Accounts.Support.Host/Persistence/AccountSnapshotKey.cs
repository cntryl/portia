namespace Acme.Accounts.Support.Host.Persistence;

readonly record struct AccountSnapshotKey(CheckpointIdentity Identity, Uuid AccountId);
