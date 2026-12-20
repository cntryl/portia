namespace Cntryl.Portia.Consumer;

public sealed class ContractAttributeDiagnosticTests
{
    [Fact]
    public void ShouldExplainMigrationGivenRemovedConditionalAttribute()
    {
        // Arrange
        const string source = """
            using Cntryl.Portia;
            public sealed record Contract(string Mode,
                [property: RequiredWhen(nameof(Mode), "scheduled")] string? When = null) : IRequest;
            """;

        // Act
        var diagnostics = GeneratorCompilation.Diagnostics(source, new PortiaJsonMetadataGenerator());

        // Assert
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "PORTIA031" &&
            diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("typed request guard", StringComparison.Ordinal));
    }

    [Fact]
    public void ShouldRemoveRangeAttributeGivenExactDecimalContractAssembly()
    {
        // Arrange
        var assembly = typeof(DecimalString).Assembly;

        // Act
        var attribute = assembly.GetType("Cntryl.Portia.DecimalStringRangeAttribute");

        // Assert
        Assert.Null(attribute);
    }

    [Theory]
    [InlineData("[Range(typeof(decimal), \"1\", \"10\")] public decimal Amount { get; init; }")]
    [InlineData("[DefaultValue(typeof(int), \"5\")] public int Amount { get; init; }")]
    [InlineData("[StringLength(2, MinimumLength = 3)] public string? Name { get; init; }")]
    [InlineData("[MinLength(-1)] public string? Name { get; init; }")]
    [InlineData("[MinLength(2)] public int Count { get; init; }")]
    [InlineData("[Required] public string? Name { private get; init; }")]
    [InlineData("[Range(typeof(decimal), \"1\", \"10\")] public decimal Amount;")]
    [InlineData("[RegularExpression(\"[\")] public string? Name { get; init; }")]
    public void ShouldRejectInvalidContractMetadataGivenUnsupportedDeclaration(string member)
    {
        // Arrange
        var source = $$"""
                       using Cntryl.Portia;
                       using System.ComponentModel;
                       using System.ComponentModel.DataAnnotations;
                       public sealed class Contract : IRequest { {{member}} }
                       """;

        // Act
        var diagnostics = GeneratorCompilation.Diagnostics(source, new PortiaJsonMetadataGenerator());

        // Assert
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "PORTIA031");
    }

    [Theory]
    [InlineData("using Len = System.ComponentModel.DataAnnotations.MinLengthAttribute;", "[Len(-1)]")]
    [InlineData("global using Len = System.ComponentModel.DataAnnotations.MinLengthAttribute;", "[Len(-1)]")]
    [InlineData("", "[System.ComponentModel.DataAnnotations.MinLength(-1)]")]
    [InlineData("", "[global::System.ComponentModel.DataAnnotations.MinLengthAttribute(-1)]")]
    [InlineData("using System.ComponentModel.DataAnnotations;", "[MinLengthAttribute(-1)]")]
    [InlineData("using Rules = System.ComponentModel.DataAnnotations;", "[Rules::MinLength(-1)]")]
    public void ShouldRejectInvalidContractMetadataGivenAttributeWrittenUnderAnotherName(string usings, string attribute)
    {
        // Arrange
        var source = $$"""
                       {{usings}}
                       public sealed class Contract : Cntryl.Portia.IRequest { {{attribute}} public string? Name { get; init; } }
                       """;

        // Act
        var diagnostics = GeneratorCompilation.Diagnostics(source, new PortiaJsonMetadataGenerator());

        // Assert
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "PORTIA031");
    }

    [Fact]
    public void ShouldNotBindAttributesGivenNamesThatCannotBeContractMetadata()
    {
        // Arrange
        const int types = 20, members = 100;
        var options = new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(
            Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Aggregate).Assembly.Location).Distinct(StringComparer.Ordinal)
            .Select(path => (Microsoft.CodeAnalysis.MetadataReference)
                TestReferences.For(path)).ToArray();

        // Compilations share the symbols of their references only while one of them is alive; a collected
        // one would make the next run reload framework metadata inside the measurement.
        var alive = new List<object>();

        long Allocated(string attribute)
        {
            var source = "using System.Text.Json.Serialization;\n" + string.Concat(Enumerable.Range(0, types).Select(
                type => "public sealed class Model" + type + " { " + string.Concat(Enumerable.Range(0, members).Select(
                    member => attribute + " public string? P" + member + " { get; init; } ")) + "}\n"));
            var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("Attributes",
                [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source, options, "Models.cs",
                    cancellationToken: TestContext.Current.CancellationToken)],
                references, new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(
                    Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
            alive.Add(compilation);
            return GeneratorCompilation.Allocated(new PortiaJsonMetadataGenerator(), compilation,
                TestContext.Current.CancellationToken);
        }

        // An attribute neither System.Text.Json nor contract facts read; JSON attributes do change the metadata.
        _ = Allocated("[System.ComponentModel.Browsable(false)]");
        var plain = Allocated(string.Empty);

        // Act
        var attributed = Allocated("[System.ComponentModel.Browsable(false)]");

        // Assert
        // Binding an attribute allocates several kilobytes; a contract project declares tens of thousands
        // that are not validation metadata, and each one was bound on every from-scratch compile.
        var perAttribute = (attributed - plain) / (types * members);
        Assert.True(perAttribute < 1024, $"Each unrelated attribute cost {perAttribute} bytes.");
        GC.KeepAlive(alive);
    }

    [Fact]
    public void ShouldAllocateInProportionToGeneratedMetadataGivenAttributedContractGraph()
    {
        // Arrange
        const int types = 40, members = 30;
        var options = new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(
            Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Aggregate).Assembly.Location).Distinct(StringComparer.Ordinal)
            .Select(path => (Microsoft.CodeAnalysis.MetadataReference)
                TestReferences.For(path)).ToArray();
        const string usings = "using System.ComponentModel; using System.ComponentModel.DataAnnotations;\n" +
                              "using System.Text.Json.Serialization; using Cntryl.Portia;\n";
        // One file per contract, as contract projects are laid out.
        var sources = Enumerable.Range(0, types).Select(type =>
                usings + "public sealed class Model" + type + " {\n" + string.Concat(Enumerable.Range(0, members)
                    .Select(member => "[JsonPropertyName(\"p" + member + "\"), Description(\"Text\"), Required, " +
                                      "StringLength(20)] public string? P" + member + " { get; init; }\n")) +
                "public Model" + ((type + 1) % types) + "? Next { get; init; } }\n")
            .Append(usings + "[JsonSerializable(typeof(Model0))]\n" +
                    "public partial class Context : JsonSerializerContext;");
        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("Metadata",
            sources.Select((source, index) => Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source,
                options, "File" + index + ".cs", cancellationToken: TestContext.Current.CancellationToken)),
            references, new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
        var generated = Microsoft.CodeAnalysis.CSharp.CSharpGeneratorDriver
            .Create(Microsoft.CodeAnalysis.GeneratorExtensions.AsSourceGenerator(new PortiaJsonMetadataGenerator()))
            .RunGenerators(compilation, TestContext.Current.CancellationToken).GetRunResult().GeneratedTrees
            .Sum(tree => tree.Length);
        // The first run binds every member and attribute, which reading them requires. A second run over
        // the same compilation finds them bound and allocates only what the generator itself does.
        _ = GeneratorCompilation.Allocated(new PortiaJsonMetadataGenerator(), compilation,
            TestContext.Current.CancellationToken);

        // Act
        var allocated = GeneratorCompilation.Allocated(new PortiaJsonMetadataGenerator(), compilation,
            TestContext.Current.CancellationToken);

        // Assert
        // Each fact was built in its own buffer and copied outward through several more, every type name was
        // formatted again at each use, and a member's attributes were gathered again for each fact read.
        // What remains is mostly the driver parsing the generated file.
        Assert.True(generated > types * members * 100, $"Only {generated} characters were generated.");
        var perCharacter = allocated / generated;
        Assert.True(perCharacter < 50, $"Each generated character cost {perCharacter} bytes.");
    }

    [Fact]
    public void ShouldIgnoreUnsupportedAttributeGivenUnrelatedModel()
    {
        // Arrange
        const string source = """
                              using System.ComponentModel.DataAnnotations;
                              public sealed class UnrelatedModel
                              {
                                  [Range(typeof(decimal), "1", "10")]
                                  public decimal Value { get; init; }
                              }
                              """;

        // Act
        var diagnostics = GeneratorCompilation.Diagnostics(source, new PortiaJsonMetadataGenerator());

        // Assert
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "PORTIA031");
    }

    [Theory]
    [InlineData("[property: DefaultValue(null)] string? Value = null")]
    [InlineData("[property: DefaultValue(float.NaN)] float Value = float.NaN")]
    public void ShouldCompileMetadataGivenNullableOrNonFiniteDefault(string parameter)
    {
        // Arrange
        var source = ContextSource("public sealed record Model(" + parameter + ");");

        // Act
        var diagnostics = GeneratorCompilation.OutputDiagnostics(source, new PortiaJsonMetadataGenerator());

        // Assert
        Assert.DoesNotContain(diagnostics,
            diagnostic => diagnostic.Severity is Microsoft.CodeAnalysis.DiagnosticSeverity.Error
                or Microsoft.CodeAnalysis.DiagnosticSeverity.Warning);
    }

    [Fact]
    public void ShouldGenerateTitleGivenDisplayOnPrimaryConstructorParameter()
    {
        // Arrange
        var source = ContextSource("public sealed record Model([Display(Name = \"Value title\")] string Value);");

        // Act
        var generated = GeneratorCompilation.GeneratedSource(source, new PortiaJsonMetadataGenerator());

        // Assert
        Assert.Contains("Title = \"Value title\"", generated, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldPreserveDefaultValueTypeGivenEnumOrValueTypeDefault(bool nullableEnum)
    {
        // Arrange
        var model = nullableEnum
            ? "public enum Mode { First = 1 } public sealed record Model([property: DefaultValue(Mode.First)] Mode? Value = Mode.First);"
            : "public sealed record Model(DateTime Value = default);";
        var source = ContextSource(model);

        // Act
        var assembly = GeneratorCompilation.Compile(source, new PortiaJsonMetadataGenerator());
        var metadata = GeneratorCompilation.Facts(assembly, "Model")!;
        var member = metadata.Members.Single();

        // Assert
        Assert.NotNull(member.BindingDefaultValue);

        if (nullableEnum)
            Assert.Equal(member.DefaultValue, member.BindingDefaultValue);
        else
            Assert.Equal(default(DateTime), Assert.IsType<DateTime>(member.BindingDefaultValue));
    }

    [Theory]
    [InlineData("[Range(typeof(decimal), \"1\", \"10\")] public decimal Value { get; init; }")]
    [InlineData("[DefaultValue(typeof(int), \"5\")] public int Value { get; init; }")]
    public void ShouldRejectMetadataWithoutReflectionGivenReferencedTypeConverterAttribute(string member)
    {
        // Arrange
        var reference = GeneratorCompilation.Reference(
            "using System.ComponentModel; using System.ComponentModel.DataAnnotations; public sealed class Model { " +
            member + " }");
        var source = ContextSource("public sealed record Holder(Model Model);");

        // Act
        var generated = GeneratorCompilation.GeneratedSource(source, [reference], new PortiaJsonMetadataGenerator());

        // Assert
        Assert.Contains("throw new global::System.InvalidOperationException", generated, StringComparison.Ordinal);
        Assert.Contains("Type-converter", generated, StringComparison.Ordinal);
        Assert.DoesNotContain("RangeAttribute(typeof", generated, StringComparison.Ordinal);
    }

    static string ContextSource(string model) => $$"""
                                                   #nullable enable
                                                   using System;
                                                   using System.ComponentModel;
                                                   using System.ComponentModel.DataAnnotations;
                                                   using System.Text.Json;
                                                   using System.Text.Json.Serialization;
                                                   using System.Text.Json.Serialization.Metadata;
                                                   using Cntryl.Portia;
                                                   {{model}}
                                                   """;
}
