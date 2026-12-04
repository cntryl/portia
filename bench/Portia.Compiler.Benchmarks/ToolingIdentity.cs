namespace Cntryl.Portia.Compiler.Benchmarks;

sealed record ToolingIdentity(string HarnessHash, string Runtime, string Roslyn, string OS, string Architecture,
    Dictionary<string, string> Assemblies);
