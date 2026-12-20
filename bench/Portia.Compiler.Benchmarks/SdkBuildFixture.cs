using System.Globalization;
using System.Xml.Linq;

namespace Cntryl.Portia.Compiler.Benchmarks;

sealed record SdkFixtureProfile(string Name, int CoreProjects, int Adapters, int Features, int Handlers, int Helpers, int Rules)
{
    public static SdkFixtureProfile Named(string size) => size switch
    {
        "small" => new("small", 2, 1, 2, 2, 3, 2),
        "large" => new("large", 30, 2, 37, 24, 60, 40),
        "sparse" or "dense" => new(size, 1, 0, 240, 0, 16, 0),
        _ => throw new ArgumentException("SDK build size must be small, large, sparse, or dense.", nameof(size))
    };
}

sealed record SdkBuildFixture(string Directory, string[] Projects, int Features, int CoreSources, string EditPath,
    string EditProject, string EditAssembly, string OriginalSource, string EditedSource, bool ExpectGeneratedSources)
{
    public const string OriginalBody = "context.Request.Quantity > 0";
    public const string EditedBody = "context.Request.Quantity > 1";
    const string SolutionFile = "Synthetic.slnx";

    public static SdkBuildFixture Create(string directory, SdkFixtureProfile profile, string version, bool hasLayoutPackage)
    {
        System.IO.Directory.CreateDirectory(directory);

        foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props" })
            File.WriteAllText(Path.Combine(directory, name), "<Project />\n");

        File.WriteAllText(Path.Combine(directory, ".editorconfig"), "root = true\n");
        var builder = new Sources(directory, version, hasLayoutPackage);

        if (profile.Name is "sparse" or "dense")
        {
            const string single = "Synthetic.Core";
            builder.Project(single, [], "Abstractions", singleCore: true);

            foreach (var (folder, name, body) in AggregateFixture.Files(profile.Features, profile.Helpers,
                         profile.Name == "dense" ? 24 : 1))
            {
                builder.Code(single, folder, name, body, importPortia: name == "SampleAggregate");
            }

            return Finish(single, Path.Combine(directory, single, AggregateFixture.HelperPath),
                profile.Features * (profile.Helpers + 1), AggregateFixture.OriginalValue, AggregateFixture.EditedValue,
                expectGenerated: false);
        }

        var common = builder.Project("Synthetic.Common", [], "Abstractions");
        var cores = Enumerable.Range(0, profile.CoreProjects)
            .Select(index => builder.Project($"Synthetic.Core.Layer{index:D2}", [common], "DependencyInjection")).ToArray();
        var features = Enumerable.Range(0, profile.Features).Select(index => $"Feature{index:D2}").ToArray();
        var editPath = "";

        for (var index = 0; index < features.Length; index++)
        {
            var feature = features[index];
            var core = cores[index % cores.Length];
            var firstHandler = builder.Feature(common, core, feature, profile, grouped: index % 2 == 0);

            if (index == 0)
                editPath = firstHandler;
        }

        for (var index = 0; index < cores.Length; index++)
        {
            var core = cores[index];
            var addFeatures = features.Where((_, featureIndex) => featureIndex % cores.Length == index)
                .Select(feature => $"\n        builder.Add{feature}();");
            var usings = features.Where((_, featureIndex) => featureIndex % cores.Length == index)
                .Select(feature => $"using {core}.Features.{feature};\n");
            var layer = $"Layer{index:D2}";
            builder.Code(core, "Hosting", layer + "HostingExtensions", $$"""
                {{string.Concat(usings)}}
                public static class {{layer}}HostingExtensions
                {
                    public static PortiaBuilder Add{{layer}}(this PortiaBuilder builder)
                    {
                        {{string.Concat(addFeatures)}}
                        return builder;
                    }
                }
                """);
        }

        var adapters = Enumerable.Range(0, profile.Adapters).Select(index =>
            builder.Adapter(index, common, cores[index], features[index])).ToArray();
        var host = builder.Project("Synthetic.Host", [.. cores, .. adapters], "DependencyInjection");
        var layerUsings = string.Concat(cores.Select(core => $"using {core}.Hosting;\n"));
        var adapterUsings = string.Concat(adapters.Select(adapter => $"using {adapter}.Hosting;\n"));
        var addAdapters = string.Concat(adapters.Select((adapter, index) => $$"""

                    services.AddStorage{{index:D2}}();
                    services.AddScoped<{{cores[index]}}.Features.{{features[index]}}.Ports.ILedgerView>(provider =>
                        provider.GetRequiredService<{{adapter}}.Features.{{features[index]}}.Repositories.LedgerView>());
            """));
        var addLayers = string.Concat(cores.Select((_, index) => $"\n        builder.AddLayer{index:D2}();"));
        builder.Code(host, "", "ApplicationHostingExtensions", $$"""
            using Microsoft.Extensions.DependencyInjection;
            {{layerUsings}}{{adapterUsings}}
            public static class ApplicationHostingExtensions
            {
                public static PortiaBuilder AddSynthetic(this IServiceCollection services)
                {
                    {{addAdapters}}
                    var builder = services.AddPortia();{{addLayers}}
                    return builder;
                }
            }
            """);

        var api = builder.Project("Synthetic.Api", [common, host], "AspNetCore");
        builder.Code(api, "", "Endpoints", """
            using Microsoft.AspNetCore.Routing;
            using Microsoft.Extensions.DependencyInjection;
            using Synthetic.Common.Features.Feature00.Commands;
            using Synthetic.Host;

            public static class Endpoints
            {
                public static PortiaBuilder AddApi(this IServiceCollection services) => services.AddSynthetic();
                public static void Map(IEndpointRouteBuilder app) => app.MapPortiaPost<Change00>("/change");
            }
            """);
        var worker = builder.Project("Synthetic.Worker", [host], "DependencyInjection");
        builder.Code(worker, "", "WorkerHostingExtensions", """
            using Microsoft.Extensions.DependencyInjection;
            using Synthetic.Host;

            public static class WorkerHostingExtensions
            {
                public static PortiaBuilder AddWorker(this IServiceCollection services) => services.AddSynthetic().AddWorkers();
            }
            """);

        var coreSources = cores.Sum(core => System.IO.Directory.EnumerateFiles(Path.Combine(directory, core),
            "*.cs", SearchOption.AllDirectories).Count());
        return Finish(cores[0], editPath, coreSources, OriginalBody, EditedBody, expectGenerated: true);

        SdkBuildFixture Finish(string editedProject, string path, int sources, string oldText, string newText, bool expectGenerated)
        {
            new XDocument(new XElement("Solution", builder.Projects.Select(project =>
                new XElement("Project", new XAttribute("Path", project + "/" + project + ".csproj")))))
                .Save(Path.Combine(directory, SolutionFile));
            var firstAssembly = Path.Combine(directory, editedProject, "obj", "Release", "net11.0", editedProject + ".dll");
            var original = File.ReadAllText(path);
            return new SdkBuildFixture(directory, [.. builder.Projects], profile.Features, sources, path, editedProject,
                firstAssembly, original, original.Replace(oldText, newText, StringComparison.Ordinal), expectGenerated);
        }
    }

    public string Solution => Path.Combine(Directory, SolutionFile);

    sealed class Sources(string root, string version, bool hasLayoutPackage)
    {
        public List<string> Projects { get; } = [];

        public string Project(string name, string[] references, string portia, bool singleCore = false)
        {
            Projects.Add(name);
            var project = new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement("PropertyGroup",
                    new XElement("TargetFramework", "net11.0"),
                    new XElement("LangVersion", "15"),
                    new XElement("Nullable", "enable"),
                    new XElement("ImplicitUsings", "enable"),
                    new XElement("TreatWarningsAsErrors", "true"),
                    new XElement("PortiaProjectStructure", "true"),
                    singleCore ? new XElement("PortiaProjectRole", "Core") : new XElement("EnableNETAnalyzers", "false"),
                    new XElement("EnableSourceControlManagerQueries", "false"),
                    new XElement("EnableSourceLink", "false"),
                    new XElement("EmitCompilerGeneratedFiles", "true")),
                new XElement("ItemGroup",
                    Package("Analyzers"), Package(portia),
                    hasLayoutPackage ? Package("Analyzers.Layout") : null,
                    references.Select(reference => new XElement("ProjectReference",
                        new XAttribute("Include", $"../{reference}/{reference}.csproj"))),
                    portia == "AspNetCore" ? new XElement("FrameworkReference",
                        new XAttribute("Include", "Microsoft.AspNetCore.App")) : null));
            System.IO.Directory.CreateDirectory(Path.Combine(root, name));
            project.Save(Path.Combine(root, name, name + ".csproj"));
            return name;
        }

        XElement Package(string name) => new("PackageReference", new XAttribute("Include", "Cntryl.Portia." + name),
            new XAttribute("Version", "[" + version + "]"));

        public string Code(string project, string folder, string name, string body, bool importPortia = true)
        {
            var space = folder.Length == 0 ? project : project + "." + folder.Replace('/', '.');
            var directory = Path.Combine(root, project, folder);
            System.IO.Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, name + ".cs");
            var header = (importPortia ? "using Cntryl.Portia;\n" : "") + $"namespace {space};\n\n";
            File.WriteAllText(path, header + body + "\n");
            return path;
        }

        public string Feature(string common, string core, string feature, SdkFixtureProfile profile, bool grouped)
        {
            var folder = "Features/" + feature;
            var contract = common + ".Features." + feature;
            var discriminator = feature.ToLowerInvariant();
            var firstHandler = "";
            var membership = grouped ? $"[RequestGroupMember<{feature}PortiaExtensions.FeatureRequests>(RequestComponentRole.Handler)]" : "";

            for (var index = 0; index < profile.Handlers; index++)
            {
                var command = $"Change{index:D2}";
                Code(common, folder + "/Commands", command, $$"""
                    [Discriminator("{{discriminator}}.change_{{index}}", 1)]
                    public sealed record {{command}}(int Quantity) : IRequest, ICallable;
                    """);
                var path = Code(core, folder + "/Handlers", command + "Handler", $$"""
                    using {{contract}}.Commands;

                    {{membership}}
                    public sealed class {{command}}Handler : IRequestHandler<{{command}}>
                    {
                        public ValueTask<Result> HandleAsync(IRequestContext<{{command}}> context, CancellationToken ct) =>
                            ValueTask.FromResult({{OriginalBody}} ? Result.Success : RequestError.Validation("quantity"));
                    }
                    """);

                if (index == 0)
                    firstHandler = path;
            }

            Code(common, folder + "/Events", "PostingAccepted", $$"""
                [Discriminator("{{discriminator}}.posting_accepted", 1)]
                public sealed record PostingAccepted(int Quantity) : DomainEvent;
                """);
            Code(core, folder + "/Aggregates", "Ledger", $$"""
                using {{contract}}.Events;
                using {{core}}.Features.{{feature}}.Aggregates.Rules;

                public sealed class Ledger(Uuid id) : Aggregate(id, new EventStreamAddress("synthetic", "{{discriminator}}", id.ToString()))
                {
                    public void Post(int quantity)
                    {
                        if (Limit00.Allows(quantity))
                            RaiseEvent(new PostingAccepted(quantity));
                    }
                }
                """);

            for (var index = 0; index < profile.Helpers; index++)
            {
                var name = $"Limit{index:D2}";
                var expression = index + 1 < profile.Helpers ? $"Limit{index + 1:D2}.Allows(quantity)" : "quantity > 0";
                Code(core, folder + "/Aggregates/Rules", name,
                    $"internal static class {name} {{ internal static bool Allows(int quantity) => {expression}; }}");
            }

            for (var index = 0; index < profile.Rules; index++)
            {
                var name = $"PostingRule{index:D2}";
                Code(core, folder + "/Rules", name,
                    $"public static class {name} {{ public static bool Allows(int quantity) => quantity >= {index.ToString(CultureInfo.InvariantCulture)}; }}");
            }

            Code(core, folder + "/Ports", "ILedgerView", "public interface ILedgerView { ValueTask<int> ReadAsync(CancellationToken ct); }");
            Code(core, folder + "/Reactors", "PostingReaction", $$"""
                using {{contract}}.Events;

                public sealed class PostingReaction : IReactorHandler<PostingAccepted>
                {
                    public ValueTask<Result> HandleAsync(IReactorContext<PostingAccepted> context, CancellationToken ct) =>
                        ValueTask.FromResult(Result.Success);
                }
                """);
            var registrations = grouped ? "builder.AddRequestGroup<FeatureRequests>();" :
                string.Concat(Enumerable.Range(0, profile.Handlers)
                    .Select(index => $"\n        builder.AddRequestHandler<Handlers.Change{index:D2}Handler>();"));
            var marker = grouped ? "internal sealed class FeatureRequests;" : "";
            Code(core, folder, feature + "PortiaExtensions", $$"""
                public static class {{feature}}PortiaExtensions
                {
                    {{marker}}

                    public static PortiaBuilder Add{{feature}}(this PortiaBuilder builder)
                    {
                        {{registrations}}
                        builder.AddReactor<Reactors.PostingReaction>("{{discriminator}}", EventStreamPattern.ForPattern("synthetic", "{{discriminator}}"));
                        return builder;
                    }
                }
                """);
            return firstHandler;
        }

        public string Adapter(int index, string common, string core, string feature)
        {
            var suffix = $"Storage{index:D2}";
            var adapter = Project("Synthetic.Adapters." + suffix, [common, core], "Abstractions");
            Code(adapter, $"Features/{feature}/Repositories", "LedgerView", $$"""
                using {{core}}.Features.{{feature}}.Ports;

                public sealed class LedgerView : ILedgerView
                {
                    public ValueTask<int> ReadAsync(CancellationToken ct) => ValueTask.FromResult(0);
                }
                """);
            Code(adapter, "Hosting", suffix + "HostingExtensions", $$"""
                using Microsoft.Extensions.DependencyInjection;
                using {{adapter}}.Features.{{feature}}.Repositories;

                public static class {{suffix}}HostingExtensions
                {
                    public static IServiceCollection Add{{suffix}}(this IServiceCollection services) =>
                        services.AddScoped<LedgerView>();
                }
                """);
            return adapter;
        }
    }
}
