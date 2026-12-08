namespace Cntryl.Portia;

sealed record ProjectionStoreRegistration(Type Port, Type Store, object? StoreKey, long? Version);
