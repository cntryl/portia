using System.Threading;
using System.Threading.Tasks;
using Cntryl.Portia;

#pragma warning disable CA1707 // Namespaces that differ only by '_' and '.' must generate distinct metadata.
namespace App_A
{
    /// <summary>A contract in a namespace that differs from another only by an underscore.</summary>
    [System.ComponentModel.Description("Referenced payload.")]
    [System.ComponentModel.DisplayName("Referenced payload title")]
    public sealed record FirstPayload([property: System.ComponentModel.Description("Referenced value."), System.ComponentModel.DataAnnotations.Required, System.ComponentModel.DataAnnotations.StringLength(64, MinimumLength = 1), System.ComponentModel.DataAnnotations.Display(Name = "Referenced value title")] string Value);
}

#pragma warning restore CA1707

namespace App
{
    /// <summary>A contract whose generated metadata must stay distinct from App_A's.</summary>
    public sealed record SecondPayload([property: System.ComponentModel.DataAnnotations.Range(0, 100), System.ComponentModel.DefaultValue(5)] int Value = 5);
}


namespace PortiaSmoke.Contracts
{
    /// <summary>Requests a payload built by the contracts assembly.</summary>
    public sealed record SmokeExternalRequest : IRequest<App_A.FirstPayload>, IReadOnlyRequest;

    /// <summary>Handles a typed request in an assembly that references only Portia.Abstractions.</summary>
    public sealed class SmokeExternalHandler : IRequestHandler<SmokeExternalRequest, App_A.FirstPayload>
    {
        /// <inheritdoc />
        public ValueTask<Result<App_A.FirstPayload>> HandleAsync(IRequestContext<SmokeExternalRequest> context, CancellationToken ct) =>
            ValueTask.FromResult(Result<App_A.FirstPayload>.Success(new App_A.FirstPayload("external")));
    }
}
