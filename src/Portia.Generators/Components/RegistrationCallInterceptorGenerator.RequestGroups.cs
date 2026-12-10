using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Cntryl.Portia;

public sealed partial class RegistrationCallInterceptorGenerator
{
    const string GroupMemberAttribute = "Cntryl.Portia.RequestGroupMemberAttribute`1";

    static void GenerateRequestGroups(IncrementalGeneratorInitializationContext context)
    {
        var members = context.SyntaxProvider.ForAttributeWithMetadataName(GroupMemberAttribute,
                static (_, _) => true,
                static (syntax, ct) => syntax.Attributes.Select(attribute =>
                    AnalyzeGroupMember((INamedTypeSymbol)syntax.TargetSymbol, attribute, ct)).ToImmutableArray())
            .SelectMany(static (group, _) => group)
            .WithTrackingName("PortiaRequestGroupMembers");
        context.RegisterSourceOutput(members.Where(static member => member.Error is not null || member.Permission is not null),
            static (output, member) =>
            {
                if (member.Permission is { } permission)
                {
                    output.ReportDiagnostic(permission.ToDiagnostic());
                }
                else
                {
                    output.ReportDiagnostic(Diagnostic.Create(InvalidRegistration, member.Location.ToLocation(),
                        member.Component, "request group member", member.Error));
                }
            });
        var valid = members.Where(static member => member.Error is null && member.Permission is null)
            .Select(static (member, _) => member.Registration).Collect();
        var files = valid.SelectMany(static (registrations, ct) =>
                GeneratedSource.Capture(output => EmitGroups(output, registrations), ct))
            .WithTrackingName("PortiaRequestGroupSources");
        context.RegisterSourceOutput(files, static (output, file) => GeneratedSource.Add(output, file.HintName, file.Source));
    }

    internal static bool IsActivatedGroupHandler(
        INamedTypeSymbol component,
        AttributeData attribute,
        HashSet<ISymbol> groups,
        CancellationToken ct
    ) => SymbolNames.Is(attribute, GroupMemberAttribute) && groups.Contains(attribute.AttributeClass!.TypeArguments[0]) &&
         AnalyzeGroupMember(component, attribute, ct) is { Error: null, Permission: null, Registration.Role: "Handler" };

    static GroupMember AnalyzeGroupMember(INamedTypeSymbol component, AttributeData attribute, CancellationToken ct)
    {
        var location = attribute.ApplicationSyntaxReference?.GetSyntax(ct).GetLocation() ?? component.Locations[0];
        var diagnosticLocation = DiagnosticLocation.From(location);
        var componentName = Type(component);
        var group = attribute.AttributeClass?.TypeArguments[0] as INamedTypeSymbol;
        var role = EnumMember(attribute.ConstructorArguments.FirstOrDefault());
        var stage = attribute.NamedArguments.FirstOrDefault(argument => argument.Key == "Stage").Value;
        var order = attribute.NamedArguments.FirstOrDefault(argument => argument.Key == "Order").Value;

        if (group is not { TypeKind: TypeKind.Class } || !SymbolEqualityComparer.Default.Equals(group.ContainingAssembly, component.ContainingAssembly))
            return Invalid("declare the group marker class in the component's assembly");

        if (GeneratedTypeShape.UnsupportedReason(group) is { } unsupported)
            return Invalid(unsupported);

        if (!SymbolEqualityComparer.Default.Equals(ApplicationBoundaryAnalyzer.FeatureNamespace(group),
                ApplicationBoundaryAnalyzer.FeatureNamespace(component)))
        {
            return Invalid("declare the group marker and its members in the same feature");
        }

        if (role is not ("Handler" or "Authorizer" or "Guard" or "Behavior"))
            return Invalid("choose a defined request component role");

        if (stage.Type is not null && role != "Authorizer")
            return Invalid("only authorizers can declare a stage");

        if (order.Type is not null && role != "Behavior")
            return Invalid("only behaviors can declare an order");

        var stageName = stage.Type is null ? "ResourceAccess" : EnumMember(stage);

        if (stageName is null)
            return Invalid("choose a defined authorization stage");

        var roleName = role.ToLowerInvariant();
        var interfaces = RoleInterfaces(component, roleName);

        if (ComponentError(component, roleName, interfaces) is { } error)
            return Invalid(error);

        var permission = role == "Handler"
            ? interfaces.Select(iface => PermissionDiagnostic(iface.TypeArguments[0], location, component.ContainingAssembly))
                .FirstOrDefault(diagnostic => diagnostic is not null)
            : null;
        return new GroupMember(new GroupRegistration(Type(group), componentName, role, stageName, order.Value as int? ?? 0),
            componentName, diagnosticLocation, null, permission);

        GroupMember Invalid(string problem) => new(default, componentName, diagnosticLocation, problem, null);
    }

    static string? EnumMember(TypedConstant constant) => constant.Type?.GetMembers().OfType<IFieldSymbol>()
        .FirstOrDefault(field => field.HasConstantValue && Equals(field.ConstantValue, constant.Value))?.Name;

    static void EmitGroups(GeneratedOutput output, ImmutableArray<GroupRegistration> registrations)
    {
        foreach (var group in registrations.Distinct().GroupBy(member => member.Group, StringComparer.Ordinal)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            output.CancellationToken.ThrowIfCancellationRequested();
            var source = new StringBuilder("""
                // <auto-generated />
                #nullable enable
                namespace Cntryl.Portia.Generated;
                file static class PortiaRequestGroup
                {
                    [global::System.Runtime.CompilerServices.ModuleInitializer]
                    internal static void Register() =>
                """).AppendLine()
                .Append("        global::Cntryl.Portia.GeneratedRequestGroup<").Append(group.Key)
                .AppendLine(">.Register(static registration =>")
                .AppendLine("        {");

            foreach (var member in group.OrderBy(member => member.Component, StringComparer.Ordinal)
                         .ThenBy(member => member.Role, StringComparer.Ordinal)
                         .ThenBy(member => member.Stage, StringComparer.Ordinal).ThenBy(member => member.Order))
            {
                output.CancellationToken.ThrowIfCancellationRequested();
                _ = source.Append("            registration.Add<").Append(member.Component)
                    .Append(">(global::Cntryl.Portia.RequestComponentRole.").Append(member.Role)
                    .Append(", global::Cntryl.Portia.AuthorizationStage.").Append(member.Stage)
                    .Append(", ").Append(member.Order.ToString(CultureInfo.InvariantCulture)).AppendLine(");");
            }

            _ = source.AppendLine("        });").AppendLine("}");
            GeneratedSource.Add(output, $"PortiaRequestGroup.{GeneratedSource.Identity(group.Key)}.g.cs", source.ToString());
        }
    }

    readonly record struct GroupRegistration(string Group, string Component, string Role, string Stage, int Order);

    sealed record GroupMember(
        GroupRegistration Registration,
        string Component,
        DiagnosticLocation Location,
        string? Error,
        RegistrationDiagnostic? Permission);
}
