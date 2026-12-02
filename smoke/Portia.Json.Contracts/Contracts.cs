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
