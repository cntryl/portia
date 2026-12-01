using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;

namespace Cntryl.Portia.Consumer;

/// <summary>One metadata reference per assembly path, shared by every compilation the tests create.</summary>
/// <remarks>
///     Roslyn copies each referenced assembly into native memory that only a finalizer releases, and the
///     garbage collector does not count it. Tests that each built fresh references to the whole framework
///     drove the parallel test host past 17 GB of native memory within seconds and got it killed. Shared
///     references also let compilations reuse the symbols already read from them.
/// </remarks>
static class TestReferences
{
    static readonly ConcurrentDictionary<string, MetadataReference> ByPath = new(StringComparer.Ordinal);

    public static MetadataReference For(string path) => ByPath.GetOrAdd(path, static path => MetadataReference.CreateFromFile(path));
}
