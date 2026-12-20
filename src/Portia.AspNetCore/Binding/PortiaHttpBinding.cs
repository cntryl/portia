using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Cntryl.Portia;

/// <summary>
///     Binding primitives called by Portia's generated endpoint code. Public because the generated
///     code lives in the consuming assembly, not because these members are meant to be called
///     directly. Map endpoints with <see cref="PortiaEndpointRouteBuilderExtensions" /> instead.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static partial class PortiaHttpBinding
{
    static readonly ConditionalWeakTable<JsonSerializerOptions, OptionsBindingCache> BindingCaches = [];

    /// <summary>Creates execution context from authenticated HTTP state and concrete endpoint facts.</summary>
    /// <param name="context">The current HTTP request.</param>
    /// <returns>Execution state carrying the caller's principal and the endpoint's ingress facts.</returns>
    public static RequestDispatchContext CreateDispatchContext(HttpContext context)
        => new RequestDispatchContext(context.User, new HttpInvocation(context.Request.Method,
                context.Request.PathBase.Add(context.Request.Path).Value ?? "/",
                (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText,
                context.TraceIdentifier), timeProvider: context.RequestServices.GetService<TimeProvider>())
            .WithValidatedTransportCredential(ReadAuthenticatedBearerCredential(context));

    /// <summary>Gets the application's frozen Portia JSON options.</summary>
    /// <param name="context">The current HTTP request.</param>
    /// <returns>The options registered by <c>AddPortia</c>.</returns>
    public static JsonSerializerOptions GetJsonOptions(HttpContext context)
        => context.RequestServices.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json);

    /// <summary>Verifies that conditional members use the generated JSON body contract.</summary>
    public static void ValidateRequiredWhen<TRequest>(
        IEndpointRouteBuilder app,
        PortiaHttpMember[] members,
        PortiaHttpMemberSources sources,
        bool hasCustomBinder
    )
    {
        if (hasCustomBinder)
            throw new InvalidOperationException("RequiredWhen needs generated JSON body binding.");

        var options = app.ServiceProvider.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json);
        var type = typeof(TRequest);
        var contract = PortiaJsonDescriptions.Metadata(options, type) ??
                       throw new InvalidOperationException($"RequiredWhen needs generated contract metadata for '{type}'.");

        foreach (var member in contract.Members)
        {
            foreach (var condition in member.RequiredWhen)
            {
                Validate(member.Name, member.Type, expectedOptional: true);
                Validate(condition.Selector, typeof(string), expectedOptional: false);
            }
        }


        void Validate(string name, Type memberType, bool expectedOptional)
        {
            var index = Array.FindIndex(members, member => string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase));

            if (index < 0 || members[index].Source != "body" || sources.Query(index) || sources.Header(index) is not null)
                throw new InvalidOperationException($"RequiredWhen member '{name}' must bind from the JSON body.");

            var member = PortiaJsonDescriptions.MemberMetadata(options, type, name);
            var fallback = member?.JsonName ?? options.PropertyNamingPolicy?.ConvertName(members[index].Name) ?? members[index].Name;
            var binding = ResolveBodyMember(options, type, memberType, index, members[index].Name, fallback);

            if (!binding.Input || expectedOptional && binding.Required || !ReferenceEquals(binding.Options, options) ||
                memberType == typeof(string) && !UsesOrdinaryStringConverter(options))
            {
                throw new InvalidOperationException($"RequiredWhen member '{name}' needs ordinary JSON value binding.");
            }
        }
    }

    // Parallel first use can create separate instances of the built-in converter.
    internal static bool UsesOrdinaryStringConverter(JsonSerializerOptions options) =>
        options.GetTypeInfo<string>().Converter.GetType() == JsonMetadataServices.StringConverter.GetType();

    /// <summary>Prepares a configured create URI and validates route and request values before dispatch.</summary>
    public static Func<object?, string>? ResolveCreatedLocation<TRequest>(HttpContext context, TRequest request) =>
        context.GetEndpoint()?.Metadata.GetMetadata<PortiaCreatedLocation<TRequest>>()?.Resolve(context, request);

    /// <summary>Ensures <c>AddHttp()</c> registered Portia's HTTP services before an endpoint is mapped.</summary>
    /// <param name="app">The endpoint route builder.</param>
    /// <exception cref="InvalidOperationException"><c>AddHttp()</c> was not called.</exception>
    public static void RequireHttpServices(IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        if (app.ServiceProvider.GetService<HttpPortiaBuilderExtensions.PortiaOpenApiMarker>() is null)
        {
            throw new InvalidOperationException(
                "Portia HTTP endpoints require AddHttp() in the shared Portia application composition.");
        }
    }

    /// <summary>
    ///     Resolves where generated binding reads each member of a request mapped without endpoint
    ///     configuration, applying the application-wide header bindings its contracts declare.
    /// </summary>
    /// <typeparam name="TRequest">The mapped request type.</typeparam>
    /// <param name="app">The endpoint route builder.</param>
    /// <param name="members">The request's constructor-bound members, in constructor order.</param>
    /// <returns>The resolved member sources.</returns>
    /// <exception cref="InvalidOperationException">An application-wide binding cannot apply to the request.</exception>
    public static PortiaHttpMemberSources ResolveMemberSources<TRequest>(
        IEndpointRouteBuilder app,
        PortiaHttpMember[] members
    )
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(members);
        return PortiaHttpMemberSources.Resolve(typeof(TRequest), members, [], new Dictionary<string, string>(),
            app.ServiceProvider.GetRequiredService<IOptions<PortiaHttpOptions>>().Value.HeaderBindings);
    }

    /// <summary>Reports whether an exact RFC 7240 preference token requests asynchronous handling.</summary>
    /// <param name="context">The current HTTP request.</param>
    /// <returns><see langword="true" /> when the caller sent <c>Prefer: respond-async</c>.</returns>
    public static bool PrefersRespondAsync(HttpContext context)
    {
        // Every mutating request asks this, so the header is matched over spans: splitting it
        // allocated an array per value and a string per token to answer one boolean.
        foreach (var header in context.Request.Headers["Prefer"])
        {
            for (var remaining = header.AsSpan(); !remaining.IsEmpty;)
            {
                var separator = remaining.IndexOf(',');
                var preference = separator < 0 ? remaining : remaining[..separator];
                remaining = separator < 0 ? default : remaining[(separator + 1)..];
                var parameters = preference.IndexOf(';');

                if (parameters >= 0)
                    preference = preference[..parameters];

                if (preference.Trim().Equals("respond-async", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    /// <summary>Resolves contextual queue route values configured on the selected endpoint.</summary>
    /// <param name="context">The current HTTP request.</param>
    /// <returns>
    ///     The values supplied by <see cref="PortiaEndpointRouteBuilderExtensions.WithPortiaRouteValues" />,
    ///     or <see cref="RequestRouteValues.None" /> when the endpoint configured none.
    /// </returns>
    public static RequestRouteValues ResolveRouteValues(HttpContext context)
    {
        var metadata = context.GetEndpoint()?.Metadata.GetMetadata<PortiaHttpRouteValues>();
        return metadata is null
            ? RequestRouteValues.None
            : metadata.Resolve(context) ??
              throw new InvalidOperationException("The endpoint route-values resolver returned null.");
    }

    /// <summary>Reads one query value, distinguishing omission from an empty string.</summary>
    /// <param name="context">The current HTTP request.</param>
    /// <param name="name">The query parameter to read.</param>
    /// <returns>The single value, or <see langword="null" /> when the parameter was not sent.</returns>
    /// <exception cref="Microsoft.AspNetCore.Http.BadHttpRequestException">The parameter was sent more than once.</exception>
    public static string? ReadQuery(HttpContext context, string name)
    {
        return !context.Request.Query.TryGetValue(name, out var values)
            ? null
            : values.Count == 1
                ? values[0]
                : throw new BadHttpRequestException($"Expected one value for '{name}'.");
    }

    /// <summary>Reads the query controls for a generated forward-page binding.</summary>
    /// <param name="context">The current HTTP request.</param>
    /// <returns>The requested page, including defaults for omitted controls.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static PageRequest ReadPageQuery(HttpContext context)
    {
        var limit = PageRequest.DefaultLimit;
        var includeTotal = false;

        if (ReadQuery(context, PageRequest.LimitName) is { } rawLimit &&
            !int.TryParse(rawLimit, CultureInfo.InvariantCulture, out limit))
        {
            throw new BadHttpRequestException("Invalid page limit.");
        }

        if (ReadQuery(context, PageRequest.IncludeTotalName) is { } rawTotal && !bool.TryParse(rawTotal, out includeTotal))
            throw new BadHttpRequestException("Invalid page total option.");

        var request = new PageRequest(ReadQuery(context, PageRequest.CursorName), limit, includeTotal);

        if (request.Validate() is { } invalid)
            throw new BadHttpRequestException(invalid.Message);

        return request;
    }

    /// <summary>Reads one HTTP header value, distinguishing omission from an empty value.</summary>
    /// <param name="context">The current HTTP request.</param>
    /// <param name="name">The header to read.</param>
    /// <returns>The single value, or <see langword="null" /> when the header was not sent.</returns>
    /// <exception cref="BadHttpRequestException">The header was sent more than once.</exception>
    public static string? ReadHeader(HttpContext context, string name)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return !context.Request.Headers.TryGetValue(name, out var values)
            ? null
            : values.Count == 1
                ? values[0]
                : throw new BadHttpRequestException($"Expected one value for '{name}'.");
    }

    /// <summary>Reads a constructor-bound property using the application's request JSON metadata.</summary>
    /// <typeparam name="TRequest">The request type whose JSON contract names the member.</typeparam>
    /// <typeparam name="TValue">The member's type.</typeparam>
    /// <param name="body">The parsed request body.</param>
    /// <param name="options">The application's frozen Portia JSON options.</param>
    /// <param name="memberIndex">The member's position in the request's primary constructor.</param>
    /// <param name="memberName">The constructor parameter's declared name.</param>
    /// <param name="fallbackName">The wire name to use when JSON metadata is unavailable.</param>
    /// <param name="nullable">Whether an explicit JSON null is a legal value.</param>
    /// <param name="hasDefault">Whether the member has a default that applies when the property is absent.</param>
    /// <param name="defaultValue">The value used when the property is absent or null and that is allowed.</param>
    /// <returns>The bound member value.</returns>
    public static TValue ReadBody<TRequest, TValue>(
        JsonElement body,
        JsonSerializerOptions options,
        int memberIndex,
        string memberName,
        string fallbackName,
        bool nullable,
        bool hasDefault,
        TValue defaultValue
    )
    {
        var binding = ResolveBodyMember(options, typeof(TRequest), typeof(TValue), memberIndex, memberName,
            fallbackName);

        if (binding.Required && !TryGetBodyProperty(body, binding.Options, binding.Name, out _))
            throw new BadHttpRequestException($"Missing required property '{binding.Name}'.");


        if (!binding.Input)
            return defaultValue;

        return ReadBody(body, binding.Options, binding.Name, nullable, hasDefault, defaultValue);
    }

    /// <summary>Reads a body property with the configured naming, converters and null contract.</summary>
    /// <typeparam name="T">The property's type.</typeparam>
    /// <param name="body">The parsed request body.</param>
    /// <param name="options">The application's frozen Portia JSON options.</param>
    /// <param name="name">The wire name of the property to read.</param>
    /// <param name="nullable">Whether an explicit JSON null is a legal value.</param>
    /// <param name="hasDefault">Whether the property has a default that applies when it is absent.</param>
    /// <param name="defaultValue">The value used when the property is absent or null and that is allowed.</param>
    /// <returns>The bound property value.</returns>
    /// <exception cref="Microsoft.AspNetCore.Http.BadHttpRequestException">
    ///     The body is not a JSON object, or the property is missing or null where that is not allowed.
    /// </exception>
    public static T ReadBody<T>(
        JsonElement body,
        JsonSerializerOptions options,
        string name,
        bool nullable,
        bool hasDefault,
        T defaultValue
    )
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new BadHttpRequestException("Expected a JSON object.");
        }

        if (!TryGetBodyProperty(body, options, name, out var value))
        {
            return hasDefault || nullable
                ? defaultValue
                : throw new BadHttpRequestException($"Missing required property '{name}'.");
        }

        if (value.ValueKind == JsonValueKind.Null && !nullable)
        {
            throw new BadHttpRequestException($"Property '{name}' cannot be null.");
        }

        var typeInfo = PortiaJsonRequestOptions.Strict(options).GetTypeInfo<T>();
        var result = value.Deserialize(typeInfo);
        return result is null && !nullable
            ? throw new BadHttpRequestException($"Property '{name}' cannot be null.")
            : result!;
    }

    /// <summary>Reports whether the body supplies the identified constructor-bound member.</summary>
    /// <typeparam name="TRequest">The request type whose JSON contract names the member.</typeparam>
    /// <typeparam name="TValue">The member's type.</typeparam>
    /// <param name="body">The parsed request body.</param>
    /// <param name="options">The application's frozen Portia JSON options.</param>
    /// <param name="memberIndex">The member's position in the request's public constructor.</param>
    /// <param name="memberName">The constructor parameter's declared name.</param>
    /// <param name="fallbackName">The wire name to use when JSON metadata is unavailable.</param>
    /// <returns>Whether the body contains the member, including as JSON null.</returns>
    public static bool HasBodyMember<TRequest, TValue>(
        JsonElement body,
        JsonSerializerOptions options,
        int memberIndex,
        string memberName,
        string fallbackName
    ) =>
        HasBodyMemberCore<TRequest, TValue>(body, options, memberIndex, memberName, fallbackName);

    static bool HasBodyMemberCore<TRequest, TValue>(
        JsonElement body,
        JsonSerializerOptions options,
        int memberIndex,
        string memberName,
        string fallbackName
    )
    {
        if (body.ValueKind != JsonValueKind.Object)
            throw new BadHttpRequestException("Expected a JSON object.");

        var binding = ResolveBodyMember(options, typeof(TRequest), typeof(TValue), memberIndex, memberName,
            fallbackName);
        var present = TryGetBodyProperty(body, binding.Options, binding.Name, out _);

        if (binding.Required && !present)
            throw new BadHttpRequestException($"Missing required property '{binding.Name}'.");

        return binding.Input && present;
    }

    /// <summary>
    ///     Reports whether a JSON object body carries the identified member at all, without applying the
    ///     member's own presence rules. Generated binding uses it to refuse a body copy of a member that
    ///     binds from the query string or a header.
    /// </summary>
    /// <typeparam name="TRequest">The request type whose JSON contract names the member.</typeparam>
    /// <typeparam name="TValue">The member's type.</typeparam>
    /// <param name="body">The parsed request body.</param>
    /// <param name="options">The application's frozen Portia JSON options.</param>
    /// <param name="memberIndex">The member's position in the request's public constructor.</param>
    /// <param name="memberName">The constructor parameter's declared name.</param>
    /// <param name="fallbackName">The wire name to use when JSON metadata is unavailable.</param>
    /// <returns>Whether the body is an object containing the member, including as JSON null.</returns>
    public static bool HasBodyProperty<TRequest, TValue>(
        JsonElement body,
        JsonSerializerOptions options,
        int memberIndex,
        string memberName,
        string fallbackName
    )
    {
        if (body.ValueKind != JsonValueKind.Object)
            return false;

        var binding = ResolveBodyMember(options, typeof(TRequest), typeof(TValue), memberIndex, memberName,
            fallbackName);
        return TryGetBodyProperty(body, binding.Options, binding.Name, out _);
    }

    /// <summary>Rejects a supplied JSON member that disagrees with its authoritative routed value.</summary>
    /// <typeparam name="TRequest">The request whose member metadata names the duplicate.</typeparam>
    /// <typeparam name="TValue">The routed member type.</typeparam>
    /// <param name="body">The parsed object body.</param>
    /// <param name="options">The application's frozen JSON options.</param>
    /// <param name="memberIndex">The member's position in the public constructor.</param>
    /// <param name="memberName">The constructor parameter's declared name.</param>
    /// <param name="fallbackName">The wire name used without member metadata.</param>
    /// <param name="expected">The value already bound from the route.</param>
    public static void ValidateRoutedBody<TRequest, TValue>(
        JsonElement body,
        JsonSerializerOptions options,
        int memberIndex,
        string memberName,
        string fallbackName,
        TValue expected
    ) =>
        ValidateRoutedBodyCore<TRequest, TValue>(body, options, memberIndex, memberName, fallbackName, expected);

    static void ValidateRoutedBodyCore<TRequest, TValue>(
        JsonElement body,
        JsonSerializerOptions options,
        int memberIndex,
        string memberName,
        string fallbackName,
        TValue expected
    )
    {
        if (body.ValueKind != JsonValueKind.Object)
            throw new BadHttpRequestException("Expected a JSON object.");

        var binding = ResolveBodyMember(options, typeof(TRequest), typeof(TValue), memberIndex, memberName,
            fallbackName);
        var comparison = binding.Options.PropertyNameCaseInsensitive
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (var property in body.EnumerateObject())
        {
            if (!string.Equals(property.Name, binding.Name, comparison))
                continue;

            var actual = property.Value.Deserialize(binding.Options.GetTypeInfo<TValue>());

            if (!EqualityComparer<TValue>.Default.Equals(expected, actual))
                throw new BadHttpRequestException("A body value conflicts with its route value.");
        }
    }

    static bool TryGetBodyProperty(JsonElement body, JsonSerializerOptions options, string name, out JsonElement value)
    {
        if (body.TryGetProperty(name, out value))
            return true;

        if (!options.PropertyNameCaseInsensitive)
            return false;

        // First match in document order, the same rule TryGetProperty already applies to an
        // exact match — and stop there rather than scanning the rest of the object.
        foreach (var property in body.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        return false;
    }

    internal static BindingMetadata ResolveBodyMember(
        JsonSerializerOptions options,
        Type requestType,
        Type valueType,
        int memberIndex,
        string memberName,
        string fallbackName
    ) =>
        BindingCaches.GetValue(options, static current => new OptionsBindingCache(current))
            .Get(requestType, valueType, memberIndex, memberName, fallbackName);

    readonly record struct BindingKey(
        Type RequestType,
        Type ValueType,
        int MemberIndex,
        string MemberName,
        string FallbackName);

    internal sealed record BindingMetadata(
        string Name,
        JsonSerializerOptions Options,
        bool Required = false,
        bool Input = true);

    sealed class OptionsBindingCache(JsonSerializerOptions options)
    {
        readonly ConcurrentDictionary<BindingKey, Lazy<BindingMetadata>> _bindings = new();

        internal BindingMetadata Get(
            Type requestType,
            Type valueType,
            int memberIndex,
            string memberName,
            string fallbackName
        ) =>
            _bindings.GetOrAdd(new BindingKey(requestType, valueType, memberIndex, memberName, fallbackName),
                static (key, state) => new Lazy<BindingMetadata>(() => Resolve(state, key),
                    LazyThreadSafetyMode.ExecutionAndPublication), options).Value;

        static BindingMetadata Resolve(JsonSerializerOptions options, BindingKey key)
        {
            JsonTypeInfo requestMetadata;

            try
            {
                requestMetadata = options.GetTypeInfo(key.RequestType);
            }
            catch (NotSupportedException)
            {
                // Generated bindings can read scalar members without constructing the request.
                // A transported request-level contract is still validated separately.
                return new BindingMetadata(key.FallbackName, options);
            }


            var properties = requestMetadata.Properties;
            // JSON property order and names can both be customized. Parameter and initializer
            // associations retain declared identity; parameterless metadata can instead retain its
            // member provider. Reading that existing provider never enumerates request members.
            var identified = properties.Where(candidate => candidate.PropertyType == key.ValueType &&
                                                           string.Equals(DeclaredName(candidate), key.MemberName,
                                                               StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var candidates = identified.Length > 0
                ? identified
                : properties.Where(candidate =>
                    candidate.PropertyType == key.ValueType && candidate.Name == key.FallbackName &&
                    DeclaredName(candidate) is null).ToArray();
            var property = candidates.Length switch
            {
                1 => candidates[0],
                0 when properties.Count == 0 => null,
                _ => throw new InvalidOperationException(
                    $"Cannot identify the JSON member for constructor parameter {key.MemberIndex} on '{key.RequestType}'.")
            };

            if (property?.CustomConverter is null && property?.NumberHandling is null)
            {
                return new BindingMetadata(property?.Name ?? key.FallbackName, options, property?.IsRequired == true,
                    PortiaJsonDescriptions.MemberMetadata(options, key.RequestType, key.MemberName)?.Input != false);
            }

            var derived = new JsonSerializerOptions(options);

            if (property.CustomConverter is not null)
                derived.Converters.Insert(0, property.CustomConverter);


            if (property.NumberHandling is { } numberHandling)
                derived.NumberHandling = numberHandling;

            return new BindingMetadata(property.Name, derived, property.IsRequired,
                PortiaJsonDescriptions.MemberMetadata(options, key.RequestType, key.MemberName)?.Input != false);
        }

        static string? DeclaredName(JsonPropertyInfo property) =>
            property.AssociatedParameter?.Name ?? (property.AttributeProvider as MemberInfo)?.Name;
    }
}
