using System.ComponentModel;

namespace Cntryl.Portia.Generated;

/// <summary>
/// Marks an assembly whose records, record structs and enums carry Portia-generated JSON metadata, so referencing
/// assemblies resolve those types instead of generating them again.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class PortiaJsonMetadataAttribute : Attribute;
