namespace Cntryl.Portia;

/// <summary>Allows an individual request with side effects to be mapped as an HTTP GET.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class AllowGetSideEffectsAttribute : Attribute;
