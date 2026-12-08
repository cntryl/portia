using System.ComponentModel;

namespace Cntryl.Portia;

public sealed partial class PortiaBuilder
{
    /// <summary>Registers the request handlers declared by a component.</summary>
    /// <typeparam name="THandler">The component whose handler role to activate.</typeparam>
    /// <returns>This builder, for chaining.</returns>
    public PortiaBuilder AddRequestHandler<THandler>() where THandler : class
    {
        var metadata = GeneratedRequestComponent<THandler>.Load();
        return AddRequestComponent(typeof(THandler), metadata?.Handler, metadata?.Events, "request handler");
    }

    /// <summary>Registers the authorizers declared by a component at the selected pipeline stage.</summary>
    /// <typeparam name="TAuthorizer">The component whose authorizer role to activate.</typeparam>
    /// <param name="stage">The pipeline stage at which its policies run.</param>
    /// <returns>This builder, for chaining.</returns>
    public PortiaBuilder AddRequestAuthorizer<TAuthorizer>(AuthorizationStage stage = AuthorizationStage.ResourceAccess)
        where TAuthorizer : class
    {
        if (!Enum.IsDefined(stage))
            throw new ArgumentOutOfRangeException(nameof(stage), stage, "Choose a defined authorization stage.");

        var metadata = GeneratedRequestComponent<TAuthorizer>.Load();
        return AddRequestComponent(typeof(TAuthorizer), metadata?.Authorizer, metadata?.Events, "request authorizer", stage);
    }

    /// <summary>Registers the declared pipeline behaviors at the given order. Lower orders execute outermost.</summary>
    /// <typeparam name="TBehavior">The component whose behavior role to activate.</typeparam>
    /// <param name="order">The position of the behavior in the pipeline.</param>
    /// <returns>This builder, for chaining.</returns>
    public PortiaBuilder AddRequestPipelineBehavior<TBehavior>(int order = 0) where TBehavior : class
    {
        var metadata = GeneratedRequestComponent<TBehavior>.Load();
        return AddRequestComponent(typeof(TBehavior), metadata?.Behavior, metadata?.Events, "request pipeline behavior", order: order);
    }

    /// <summary>Registers the request guards declared by a component.</summary>
    /// <typeparam name="TGuard">The component whose guard role to activate.</typeparam>
    /// <returns>This builder, for chaining.</returns>
    public PortiaBuilder AddRequestGuard<TGuard>() where TGuard : class
    {
        var metadata = GeneratedRequestComponent<TGuard>.Load();
        return AddRequestComponent(typeof(TGuard), metadata?.Guard, metadata?.Events, "request guard");
    }

    /// <summary>Applies the declaring assembly's generated event metadata once.</summary>
    /// <param name="events">The shared event registration callback.</param>
    /// <returns>This builder, for chaining.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public PortiaBuilder AddGeneratedComponentEvents(Action<IPortiaComponentRegistration> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        return AddGeneratedRegistrations(events, builder =>
        {
            var registrations = new RequestComponentRegistration();
            events(registrations);

            foreach (var register in registrations.Events)
                register(builder);
        });
    }

    PortiaBuilder AddRequestComponent(
        Type type,
        Action<IPortiaComponentRegistration>? register,
        Action<IPortiaComponentRegistration>? events,
        string role,
        AuthorizationStage stage = AuthorizationStage.ResourceAccess,
        int order = 0
    )
    {
        if (register is null)
        {
            throw new InvalidOperationException(
                $"No generated {role} metadata exists for '{type}'. Enable Portia.Generators in the declaring assembly and implement the corresponding Portia interface.");
        }

        lock (_generatedRegistrationGate)
        {
            var registrations = new RequestComponentRegistration(stage, order);
            register(registrations);

            // Materialize the entire selected role and check it before changing the service collection.
            foreach (var handler in registrations.Handlers)
                ValidateHandler(handler);

            foreach (var authorizer in registrations.Authorizers)
                ValidateAuthorizer(authorizer);

            foreach (var request in registrations.Requests)
                ValidateRequest(request);

            foreach (var behavior in registrations.Behaviors)
                ValidateBehavior(behavior);

            if (events is not null)
                _ = AddGeneratedComponentEvents(events);

            foreach (var handler in registrations.Handlers)
                _ = AddGeneratedHandler(handler);

            foreach (var authorizer in registrations.Authorizers)
                _ = AddGeneratedAuthorizer(authorizer);

            foreach (var guard in registrations.Guards)
                _ = AddGeneratedGuard(guard);

            foreach (var behavior in registrations.Behaviors)
                _ = AddGeneratedBehavior(behavior);

            foreach (var request in registrations.Requests)
                _ = AddGeneratedRequest(request);
        }

        return this;
    }
}
