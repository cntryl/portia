using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cntryl.Portia;

static class ContractAttributeDiagnostics
{
    static readonly DiagnosticDescriptor Invalid = new("PORTIA031", "Invalid contract metadata",
        "Contract metadata '{0}' cannot be generated: {1}", "Portia", DiagnosticSeverity.Error, true);

    internal static void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var diagnostics = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is AttributeSyntax,
            static (syntax, ct) => Inspect(syntax, ct)).Where(static diagnostic => diagnostic is not null);
        var requests = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is TypeDeclarationSyntax { BaseList: not null },
            static (syntax, ct) => syntax.SemanticModel.GetDeclaredSymbol(syntax.Node, ct) is INamedTypeSymbol type &&
                                   type.AllInterfaces.Any(contract =>
                                       contract.ToDisplayString() == "Cntryl.Portia.IRequestBase")
                ? JsonDescriptionEmission.ContractTypes([type])
                : []).Collect();
        // Discriminated contracts (events and transported requests) own the attributes of their graphs. Other types get
        // metadata too, but their facts throw only if Portia is ever asked for them, so they never fail a build.
        var json = context.SyntaxProvider.ForAttributeWithMetadataName("Cntryl.Portia.DiscriminatorAttribute",
                static (node, _) => node is TypeDeclarationSyntax,
                static (syntax, _) => syntax.TargetSymbol is INamedTypeSymbol type && JsonShapeReader.Contract(type, syntax.SemanticModel.Compilation)
                    ? JsonDescriptionEmission.ContractTypes([type])
                    : [])
            .Collect();
        var owners = requests.Combine(json).Select(static (input, _) => input.Left.Concat(input.Right)
            .SelectMany(types => types).ToImmutableHashSet(StringComparer.Ordinal));
        context.RegisterSourceOutput(diagnostics.Combine(owners), static (output, input) =>
        {
            var diagnostic = input.Left!;

            if (input.Right.Contains(diagnostic.Owner))
            {
                output.ReportDiagnostic(Diagnostic.Create(Invalid, diagnostic.Location.ToLocation(), diagnostic.Name,
                    diagnostic.Reason));
            }
        });
    }

    static Problem? Inspect(GeneratorSyntaxContext context, CancellationToken ct)
    {
        var syntax = (AttributeSyntax)context.Node;

        if (!ContractAttributeNames.MayName(syntax, context.SemanticModel.Compilation))
            return null;

        if (context.SemanticModel.GetSymbolInfo(syntax, ct).Symbol is not IMethodSymbol constructor)
            return null;

        var name = constructor.ContainingType.ToDisplayString();

        if (!JsonDescriptionEmission.IsValidationAttribute(name) &&
            name != "System.ComponentModel.DefaultValueAttribute" && name != RequiredWhenShape.AttributeName)
        {
            return null;
        }

        var owner = syntax.Parent?.Parent;
        var symbol = owner is FieldDeclarationSyntax field
            ? context.SemanticModel.GetDeclaredSymbol(field.Declaration.Variables[0], ct)
            : owner is null
                ? null
                : context.SemanticModel.GetDeclaredSymbol(owner, ct);
        var attribute = symbol?.GetAttributes()
            .FirstOrDefault(candidate => candidate.ApplicationSyntaxReference?.Span == syntax.Span);

        if (attribute is null)
            return null;

        var args = attribute.ConstructorArguments;
        string? reason = null;

        if (name == RequiredWhenShape.AttributeName && symbol?.ContainingType is { } contract)
        {
            var property = symbol as IPropertySymbol ?? contract.GetMembers().OfType<IPropertySymbol>()
                .FirstOrDefault(member => string.Equals(member.Name, symbol.Name, StringComparison.OrdinalIgnoreCase));

            if (property is null || RequiredWhenShape.Resolve(contract, property, attribute) is null)
                reason = "RequiredWhen needs a readable constructor-bound nullable member with a null omitted value and a separate readable string selector without a default.";
        }


        if (name is "System.ComponentModel.DataAnnotations.RangeAttribute"
                or "System.ComponentModel.DefaultValueAttribute" &&
            args.FirstOrDefault().Kind == TypedConstantKind.Type)
        {
            reason =
                "Type-converter overloads are not NativeAOT-safe. Use a literal numeric/string overload, or an explicit typed request guard for other value types.";
        }
        else if (name.EndsWith("MinLengthAttribute", StringComparison.Ordinal) &&
                 args.FirstOrDefault().Value is int minimum && minimum < 0)
        {
            reason = "MinLength must be nonnegative.";
        }
        else if (name.EndsWith("MaxLengthAttribute", StringComparison.Ordinal) &&
                 args.FirstOrDefault().Value is int maximum && maximum < -1)
        {
            reason = "MaxLength must be nonnegative or -1 (unbounded).";
        }
        else if (name.EndsWith("StringLengthAttribute", StringComparison.Ordinal) &&
                 args.FirstOrDefault().Value is int length)
        {
            var min =
                attribute.NamedArguments.FirstOrDefault(pair => pair.Key == "MinimumLength").Value.Value as int? ?? 0;

            if (length < 0 || min < 0 || min > length)
                reason = "StringLength requires 0 <= MinimumLength <= MaximumLength.";
        }
        else if (name.EndsWith("RegularExpressionAttribute", StringComparison.Ordinal) &&
                 args.FirstOrDefault().Value is string pattern)
        {
            try
            {
                _ = new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(2));
            }
            catch (ArgumentException error)
            {
                reason = "The .NET regular expression is invalid: " + error.Message;
            }
        }
        else if (name == "System.ComponentModel.DefaultValueAttribute" && symbol is IPropertySymbol property)
        {
            var parameter = property.ContainingType.InstanceConstructors.SelectMany(ctor => ctor.Parameters)
                .FirstOrDefault(candidate => candidate.HasExplicitDefaultValue &&
                                             string.Equals(candidate.Name, property.Name,
                                                 StringComparison.OrdinalIgnoreCase));

            if (parameter is not null &&
                Convert.ToString(parameter.ExplicitDefaultValue, CultureInfo.InvariantCulture) !=
                Convert.ToString(args.FirstOrDefault().Value, CultureInfo.InvariantCulture))
            {
                reason =
                    "DefaultValue contradicts the known constructor default; the attribute does not initialize the property.";
            }
        }


        if (attribute.NamedArguments.Any(pair =>
                pair.Key == "ErrorMessageResourceType" && !pair.Value.IsNull))
        {
            reason =
                "Resource-backed validation requires reflection. Use a literal ErrorMessage or a typed request guard.";
        }

        var memberType = symbol switch
        {
            IPropertySymbol propertyType => propertyType.Type,
            IFieldSymbol fieldType => fieldType.Type,
            IParameterSymbol parameterType => parameterType.Type,
            _ => null
        };

        if (JsonDescriptionEmission.IsValidationAttribute(name) && symbol is IPropertySymbol
            {
                GetMethod.DeclaredAccessibility: not Accessibility.Public
            })
        {
            reason = "Value validation needs an accessible public getter; otherwise its rule cannot be enforced.";
        }

        if (name is "System.ComponentModel.DataAnnotations.MinLengthAttribute"
                or "System.ComponentModel.DataAnnotations.MaxLengthAttribute" &&
            memberType is not null && JsonDescriptionEmission.CountExpression(memberType) is null)
        {
            reason = "Length validation needs a string, array, ICollection<T> or IReadOnlyCollection<T>.";
        }

        if (name == "Cntryl.Portia.DecimalStringRangeAttribute" && memberType is not null)
        {
            var scalar = memberType is INamedTypeSymbol
            {
                OriginalDefinition.SpecialType: SpecialType.System_Nullable_T
            } nullable ? nullable.TypeArguments[0] : memberType;

            if (scalar is not INamedTypeSymbol named || !SymbolNames.Is(named, "Cntryl.Portia.DecimalString"))
                reason = "DecimalStringRange requires a DecimalString or nullable DecimalString member.";
            else if (args.Length == 2 && args[0].IsNull && args[1].IsNull)
                reason = "DecimalStringRange requires at least one bound.";
        }


        var containingType = symbol as INamedTypeSymbol ?? symbol?.ContainingType;
        return reason is null || containingType is null
            ? null
            : new Problem(name, reason,
                containingType.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                DiagnosticLocation.From(syntax.GetLocation()));
    }

    sealed record Problem(string Name, string Reason, string Owner, DiagnosticLocation Location);
}

// Contract projects are mostly attributes that are not validation metadata (JSON names, documentation), and
// binding one costs kilobytes. An attribute is bound only when its written name could be one this generator
// inspects: the name itself, or an alias, which may stand for anything.
static class ContractAttributeNames
{
    static readonly HashSet<string> Inspected =
    [
        "Required", "Range", "MinLength", "MaxLength", "StringLength", "RegularExpression", "EmailAddress", "Url",
        "DecimalStringRange", "DefaultValue", "RequiredWhen"
    ];

    // Trees outlive the compilations of an edit session, so each file's aliases are read once.
    static readonly ConditionalWeakTable<SyntaxTree, Aliases> ByTree = new();
    static readonly ConditionalWeakTable<Compilation, HashSet<string>> GlobalByCompilation = new();

    // Names JSON metadata and contract facts read beyond the validation set: anything System.Text.Json declares
    // starts with "Json".
    static readonly HashSet<string> Described =
    [
        "Description", "Display", "DisplayName", "Obsolete", "Discriminator", "Required", "Range", "MinLength", "MaxLength",
        "StringLength", "RegularExpression", "EmailAddress", "Url", "DecimalStringRange", "DefaultValue", "RequiredWhen",
        "AllowNull", "DisallowNull", "MaybeNull", "NotNull"
    ];

    /// <summary>
    /// Whether binding <paramref name="symbol"/>'s attributes can matter to generated JSON metadata or facts. Binding
    /// costs kilobytes per attribute and the final compile does not reuse it, so attributes are read by written name
    /// first; a symbol from metadata, or one whose attributes might be aliased, is always bound.
    /// </summary>
    public static bool MayDescribe(ISymbol symbol, Compilation compilation)
    {
        if (symbol.DeclaringSyntaxReferences.IsEmpty)
            return true;

        foreach (var reference in symbol.DeclaringSyntaxReferences)
        {
            var node = reference.GetSyntax();
            var lists = node switch
            {
                MemberDeclarationSyntax member => member.AttributeLists,
                ParameterSyntax parameter => parameter.AttributeLists,
                VariableDeclaratorSyntax { Parent.Parent: MemberDeclarationSyntax field } => field.AttributeLists,
                _ => default
            };

            foreach (var list in lists)
            {
                foreach (var attribute in list.Attributes)
                {
                    var name = Simple(Written(attribute));

                    if (name is null || name.StartsWith("Json", StringComparison.Ordinal) || Described.Contains(name) ||
                        ByTree.GetValue(attribute.SyntaxTree, Read).Local.Contains(name) ||
                        GlobalByCompilation.GetValue(compilation, Global).Contains(name))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    static string? Written(AttributeSyntax attribute) => attribute.Name switch
    {
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax qualified => qualified.Name.Identifier.ValueText,
        SimpleNameSyntax simple => simple.Identifier.ValueText,
        _ => null
    };

    public static bool MayName(AttributeSyntax attribute, Compilation compilation)
    {
        var name = Simple(attribute.Name switch
        {
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax qualified => qualified.Name.Identifier.ValueText,
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            _ => null
        });
        return name is null || Inspected.Contains(name) ||
               ByTree.GetValue(attribute.SyntaxTree, Read).Local.Contains(name) ||
               GlobalByCompilation.GetValue(compilation, Global).Contains(name);
    }

    static HashSet<string> Global(Compilation compilation)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);

        foreach (var tree in compilation.SyntaxTrees)
            names.UnionWith(ByTree.GetValue(tree, Read).Global);

        return names;
    }

    static Aliases Read(SyntaxTree tree)
    {
        var aliases = new Aliases();

        foreach (var directive in tree.GetRoot()
                     .DescendantNodes(node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                     .OfType<UsingDirectiveSyntax>())
        {
            if (directive.Alias is { } alias && Simple(alias.Name.Identifier.ValueText) is { } name)
                _ = (directive.GlobalKeyword.RawKind != 0 ? aliases.Global : aliases.Local).Add(name);
        }

        return aliases;
    }

    // An attribute may be written with or without its suffix, whatever its declaration or alias is called.
    static string? Simple(string? name) =>
        name is not null && name.Length > 9 && name.EndsWith("Attribute", StringComparison.Ordinal)
            ? name.Substring(0, name.Length - 9)
            : name;

    sealed class Aliases
    {
        public HashSet<string> Local { get; } = [];
        public HashSet<string> Global { get; } = [];
    }
}
