using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cntryl.Portia;

public sealed partial class RegistrationCallInterceptorGenerator
{
    static Call? AnalyzeComponentRegistration(IMethodSymbol method, string role, Location location)
    {
        if (method.TypeArguments[0] is not INamedTypeSymbol type || type.TypeKind == TypeKind.Error)
            return null;

        var selected = RoleInterfaces(type, role);
        var error = ComponentError(type, role, selected);
        var permission = role == "handler" && error is null
            ? selected.Select(iface => PermissionDiagnostic(iface.TypeArguments[0], location, type.ContainingAssembly))
                .FirstOrDefault(diagnostic => diagnostic is not null)
            : null;

        return error is null && permission is null
            ? null
            : new Call(null, role, null, error, DiagnosticLocation.From(location), permission, type.ToDisplayString());
    }

    static INamedTypeSymbol[] RoleInterfaces(INamedTypeSymbol type, string role)
    {
        var interfaces = role switch
        {
            "handler" => PortiaComponentRoles.Handler,
            "authorizer" => PortiaComponentRoles.Authorizer,
            "behavior" => PortiaComponentRoles.Behavior,
            _ => PortiaComponentRoles.Guard
        };
        return type.AllInterfaces.Where(iface => PortiaComponentRoles.Is(iface, interfaces)).ToArray();
    }

    static string? ComponentError(INamedTypeSymbol type, string role, INamedTypeSymbol[] selected)
    {
        if (selected.Length == 0)
            return $"the type does not implement a Portia {role} interface";

        if (type.IsAbstract)
            return "use a concrete component class";

        if (GeneratedTypeShape.UnsupportedReason(type) is { } unsupported)
            return unsupported;

        if (role == "handler" && selected.Any(iface =>
                PermissionAttribute(iface.TypeArguments[0]) is { } attribute &&
                string.IsNullOrWhiteSpace(attribute.ConstructorArguments.FirstOrDefault().Value as string)))
        {
            return "RequiresPermission must declare a non-blank permission";
        }

        if (role is "handler" or "authorizer" && selected.GroupBy(iface => iface.TypeArguments[0], SymbolEqualityComparer.Default)
                .Any(group => group.Count() > 1))
        {
            return $"use only one {role} interface per request type";
        }

        return null;
    }

    static RequestComponentModel? DeclaredComponent(GeneratorSyntaxContext context, CancellationToken ct)
    {
        var declaration = (TypeDeclarationSyntax)context.Node;

        if (context.SemanticModel.GetDeclaredSymbol(declaration, ct) is not INamedTypeSymbol
            { TypeKind: TypeKind.Class, IsAbstract: false } type || !GeneratedTypeShape.IsSupported(type))
        {
            return null;
        }

        var handler = RoleBody(type, declaration.GetLocation(), "handler");
        var authorizer = RoleBody(type, declaration.GetLocation(), "authorizer");
        var guard = RoleBody(type, declaration.GetLocation(), "guard");
        var behavior = RoleBody(type, declaration.GetLocation(), "behavior");
        return handler is null && authorizer is null && guard is null && behavior is null
            ? null
            : new RequestComponentModel(Type(type), handler, authorizer, guard, behavior);
    }

    static string? RoleBody(INamedTypeSymbol type, Location location, string role)
    {
        var interfaces = RoleInterfaces(type, role);

        if (interfaces.Length == 0)
            return null;

        if (ComponentError(type, role, interfaces) is { } error)
            return ThrowRegistrationError($"Cannot register '{type}' as a Portia {role}: {error}.");

        if (role == "handler")
        {
            foreach (var iface in interfaces)
            {
                if (PermissionDiagnostic(iface.TypeArguments[0], location, type.ContainingAssembly) is { } diagnostic)
                    return ThrowRegistrationError(diagnostic.ToDiagnostic().GetMessage(CultureInfo.InvariantCulture));
            }
        }

        var body = new StringBuilder();

        foreach (var iface in interfaces)
        {
            var request = iface.TypeArguments[0];
            var method = iface.OriginalDefinition.MetadataName switch
            {
                "IStreamRequestHandler`2" => "AddStreamHandler",
                "IRequestAuthorizer`1" => "AddRequestAuthorizer",
                "IRequestPermissionAuthorizer`1" => "AddPermissionAuthorizer",
                "IRequestGuard`1" => "AddRequestGuard",
                "IRequestPipelineBehavior`1" or "IRequestPipelineBehavior`2" => "AddRequestBehavior",
                "IStreamRequestPipelineBehavior`2" => "AddStreamBehavior",
                _ => "AddRequestHandler"
            };
            _ = body.Append("registration.").Append(method).Append('<')
                .Append(Type(request)).Append(", ").Append(Type(type));

            if (iface.TypeArguments.Length == 2)
                _ = body.Append(", ").Append(Type(iface.TypeArguments[1]));

            _ = body.Append(">(");

            if (role == "handler")
            {
                var staticPermission = StaticPermission(request);
                _ = body.Append(staticPermission is null ? Permission(request, null, type.ContainingAssembly) : "null")
                    .Append(", ")
                    .Append(staticPermission is null ? "null" : SyntaxFactory.Literal(staticPermission).Text);
            }

            _ = body.AppendLine(");");

            if (role == "handler" && RequestTransportDiscovery.GetRequestTransportComponent(request) is { } transport)
                _ = body.Append("registration.AddRequest(").Append(RequestExpression(transport)).AppendLine(");");
        }

        return body.ToString();
    }

    static string ThrowRegistrationError(string message) =>
        $"throw new global::System.InvalidOperationException({RequestTransportDiscovery.FormatStringLiteral(message)});";

    static string SharedType(string assemblyIdentity) =>
        "PortiaSharedRegistrations_" + GeneratedSource.Identity(assemblyIdentity);

    static void GenerateComponents(
        GeneratedOutput output,
        ImmutableArray<RequestComponentModel> components,
        SharedRegistrationsModel shared,
        string sharedType
    )
    {
        if (shared.Events.Length != 0)
        {
            var method = GeneratedSource.StatementTree(output, "Cntryl.Portia.Generated", sharedType, "RegisterEvents",
                "global::Cntryl.Portia.IPortiaComponentRegistration", "registration",
                shared.Events.Split(new[] { (char)13, (char)10 }, StringSplitOptions.RemoveEmptyEntries),
                "PortiaShared.RegisterEvents");
            GeneratedSource.Add(output, "PortiaComponentEvents.g.cs", $$"""
                // <auto-generated />
                #nullable enable
                namespace Cntryl.Portia.Generated;

                internal static partial class {{sharedType}}
                {
                    internal static readonly global::System.Action<global::Cntryl.Portia.IPortiaComponentRegistration> Events = {{method}};
                }
                """);
        }

        if (components.IsDefaultOrEmpty)
            return;

        foreach (var group in GeneratedSource.Buckets(components, component => component.TypeName, output.CancellationToken))
        {
            var source = new StringBuilder()
                .AppendLine("// <auto-generated />")
                .AppendLine("#nullable enable")
                .AppendLine("namespace Cntryl.Portia.Generated;")
                .AppendLine("file static class PortiaRequestComponents")
                .AppendLine("{")
                .AppendLine("    [global::System.Runtime.CompilerServices.ModuleInitializer]")
                .AppendLine("    internal static void Register()")
                .AppendLine("    {");

            foreach (var component in group.Items)
            {
                _ = source.Append("        global::Cntryl.Portia.GeneratedRequestComponent<").Append(component.TypeName)
                    .AppendLine(">.Register(");
                AppendRole(component.Handler);
                AppendRole(component.Authorizer);
                AppendRole(component.Guard);
                AppendRole(component.Behavior);
                _ = source.Append("            ").Append(shared.Events.Length == 0 ? "null" : sharedType + ".Events")
                    .AppendLine(");");
            }

            _ = source.AppendLine("    }").AppendLine("}");
            var hint = group.Key.Length == 0 ? "PortiaRequestComponents.g.cs" : $"PortiaRequestComponents.{group.Key}.g.cs";
            GeneratedSource.Add(output, hint, source.ToString());

            void AppendRole(string? body)
            {
                if (body is null)
                {
                    _ = source.AppendLine("            null,");
                    return;
                }

                _ = source.AppendLine("            static registration =>")
                    .AppendLine("            {")
                    .Append(Indent(body))
                    .AppendLine("            },");
            }
        }
    }

    sealed record RequestComponentModel(string TypeName, string? Handler, string? Authorizer, string? Guard, string? Behavior);
}
