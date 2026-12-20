namespace Cntryl.Portia.Consumer;

public sealed class ApplicationContractAnalyzerTests
{
    [Theory]
    [InlineData("public bool IsValid() => true;")]
    [InlineData("public int Total => 2 + 2;")]
    [InlineData("public int Total { get { return 4; } }")]
    [InlineData("public Price() { }")]
    [InlineData("public static Price operator +(Price left, Price right) => left;")]
    [InlineData("public System.Guid Id { get; init; } = System.Guid.NewGuid();")]
    public void ShouldReportBehaviorGivenExecutableCommonMember(string member)
    {
        // Arrange
        var source = $"namespace Shop.Common.Features.Orders.Values; public record Price {{ {member} }}";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Common", [new ApplicationContractAnalyzer(), new ApplicationLayoutContractAnalyzer()],
            [("Features/Orders/Values/Price.cs", source)]);

        // Assert
        _ = Assert.Single(diagnostics, item => item.Id == "PORTIA209");
    }

    [Theory]
    [InlineData("public record Price(decimal Amount);")]
    [InlineData("public class Price { public decimal Amount { get; init; } = 0; }")]
    [InlineData("public enum Currency { Usd, Cad }")]
    public void ShouldAllowDataGivenDeclarativeCommonType(string declaration)
    {
        // Arrange
        var source = "namespace Shop.Common.Features.Orders.Values; " + declaration;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Common", [new ApplicationContractAnalyzer(), new ApplicationLayoutContractAnalyzer()],
            [("Features/Orders/Values/Price.cs", source)]);

        // Assert
        Assert.Empty(diagnostics);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/Pricing/Discounts")]
    public void ShouldKeepValueConstructionExemptionGivenNestedFeatureRole(string subfolder)
    {
        // Arrange
        const string source = """
                              public sealed record Discount
                              {
                                  public Discount(decimal ratio) => Validate(ratio);
                                  private static void Validate(decimal ratio)
                                  {
                                      if (ratio is < 0 or > 1) throw new System.ArgumentOutOfRangeException(nameof(ratio));
                                  }
                                  public bool CanApprove() => true;
                              }
                              """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Common", [new ApplicationContractAnalyzer(), new ApplicationLayoutContractAnalyzer()],
            [($"Features/Orders/Values{subfolder}/Discount.cs", source)]);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA209");
        Assert.Contains("CanApprove", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldAllowValueConstructionGivenSealedRecordInValues()
    {
        // Arrange
        const string source = """
                              namespace Shop.Common.Features.Orders.Values;
                              public sealed record Price
                              {
                                  public decimal Amount { get; }
                                  public Price(decimal amount) { if (amount < 0) throw new System.ArgumentOutOfRangeException(nameof(amount)); Amount = decimal.Round(amount, 2); }
                                  public decimal Total() => Amount;
                              }
                              """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Common", [new ApplicationContractAnalyzer(), new ApplicationLayoutContractAnalyzer()],
            [("Features/Orders/Values/Price.cs", source)]);

        // Assert
        var behavior = Assert.Single(diagnostics, item => item.Id == "PORTIA209");
        Assert.Contains("Total", behavior.GetMessage(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Converters")]
    [InlineData("Values")]
    public void ShouldAllowConverterBehaviorGivenSerializationRole(string role)
    {
        // Arrange
        const string source = """
                              using System;
                              using System.Text.Json;
                              using System.Text.Json.Serialization;
                              public sealed class RatioConverter : JsonConverter<decimal>
                              {
                                  public override decimal Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
                                      => reader.GetDecimal();
                                  public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options)
                                      => writer.WriteNumberValue(value);
                                  public bool Approves(decimal value) => value > 0;
                              }
                              """;
        var folder = role == "Converters" ? "Serialization/Converters" : role;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Common", [new ApplicationContractAnalyzer(), new ApplicationLayoutContractAnalyzer()],
            [($"Features/Orders/{folder}/RatioConverter.cs", source)]);

        // Assert
        var behavior = diagnostics.Where(item => item.Id == "PORTIA209").ToArray();

        if (role == "Converters")
        {
            var diagnostic = Assert.Single(behavior);
            Assert.Contains("Approves", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture),
                StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(3, behavior.Length);
        }
    }

    [Fact]
    public void ShouldAllowSafeStringRepresentationGivenCommonValueRecord()
    {
        // Arrange
        const string source = """
                              namespace Shop.Common.Features.Orders.Values;
                              public sealed record Secret
                              {
                                  public override string ToString() => "Secret { [REDACTED] }";
                              }
                              """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Common", [new ApplicationContractAnalyzer(), new ApplicationLayoutContractAnalyzer()],
            [("Features/Orders/Values/Secret.cs", source)]);

        // Assert
        Assert.Empty(diagnostics);
    }

    [Theory]
    [InlineData("public record Price", "Features/Orders/Values/Price.cs")]
    [InlineData("public sealed record Price", "Features/Orders/Models/Price.cs")]
    [InlineData("public sealed class Price", "Features/Orders/Values/Price.cs")]
    public void ShouldReportConstructorGivenTypeOtherThanSealedValueRecord(string declaration, string path)
    {
        // Arrange
        var source = $"{declaration} {{ public Price() {{ }} }}";

        // Act
        var diagnostics =
            ApplicationAnalyzerCompilation.Analyze("Shop.Common", [new ApplicationContractAnalyzer(), new ApplicationLayoutContractAnalyzer()], [(path, source)]);

        // Assert
        _ = Assert.Single(diagnostics, item => item.Id == "PORTIA209");
    }

    [Theory]
    [InlineData("", "Commands", "IRequest")]
    [InlineData("[Discriminator(\"orders.place\")]", "Commands", "IRequest")]
    [InlineData("[Discriminator(\"orders.place\", 0)]", "Commands", "IRequest")]
    [InlineData("[Discriminator(\"orders.PlaceOrder\", 1)]", "Commands", "IRequest")]
    [InlineData("[Discriminator(\"orders.place.order\", 1)]", "Commands", "IRequest")]
    [InlineData("[Discriminator(\"orders.place\\n\", 1)]", "Commands", "IRequest")]
    [InlineData("[Discriminator(\"orders.place__order\", 1)]", "Commands", "IRequest")]
    [InlineData("", "Queries", "IStreamRequest<int>")]
    [InlineData("", "Events", "DomainEvent")]
    public void ShouldReportWireIdentityGivenMissingOrInvalidDiscriminator(
        string attribute,
        string folder,
        string contract
    )
    {
        // Arrange
        var source =
            $"using Cntryl.Portia; namespace Shop.Common.Features.Orders.{folder}; {attribute} public record PlaceOrder : {contract};";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Common", [new ApplicationContractAnalyzer(), new ApplicationLayoutContractAnalyzer()],
            [($"Features/Orders/{folder}/PlaceOrder.cs", source)]);

        // Assert
        _ = Assert.Single(diagnostics, item => item.Id == "PORTIA210");
    }

    [Theory]
    [InlineData("[Discriminator(\"orders.place_order\", 1)]", "Orders")]
    [InlineData("[Discriminator(name: \"orders.place_order\", version: 2)]", "Orders")]
    [InlineData("[Discriminator(version: 2, name: \"order_lines.place_order\")]", "OrderLines")]
    [InlineData("[Discriminator(\"vat_reports.request_report\", 1)]", "VATReports")]
    [InlineData("[Discriminator(\"original_feature.place_order\", 1)]", "RenamedFeature")]
    public void ShouldAllowWireIdentityGivenExplicitFeatureAndVersion(string attribute, string feature)
    {
        // Arrange
        var source =
            $"using Cntryl.Portia; namespace Shop.Common.Features.{feature}.Commands; {attribute} public record PlaceOrder : IRequest;";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Common", [new ApplicationContractAnalyzer(), new ApplicationLayoutContractAnalyzer()],
            [($"Features/{feature}/Commands/PlaceOrder.cs", source)]);

        // Assert
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ShouldReportWireIdentityWithoutAnalyzerTimeoutGivenVeryLongInvalidName()
    {
        // Arrange
        var source =
            $"using Cntryl.Portia; namespace Shop.Common.Features.Orders.Commands; " +
            $"[Discriminator(\"orders.{new string('a', 5_000_000)}!\", 1)] public record PlaceOrder : IRequest;";

        // Act
        var original = ApplicationAnalyzerCompilation.Analyze("Shop.Common", [new ApplicationContractAnalyzer(), new ApplicationLayoutContractAnalyzer()],
            [("Features/Orders/Commands/PlaceOrder.cs", source)]);
        var withLeadingComment = ApplicationAnalyzerCompilation.Analyze("Shop.Common",
            [new ApplicationContractAnalyzer(), new ApplicationLayoutContractAnalyzer()],
            [("Features/Orders/Commands/PlaceOrder.cs", "// leading documentation\n" + source)]);

        // Assert
        _ = Assert.Single(original, item => item.Id == "PORTIA210");
        _ = Assert.Single(withLeadingComment, item => item.Id == "PORTIA210");
        Assert.Equal(original.Select(item => item.Id).Order(StringComparer.Ordinal),
            withLeadingComment.Select(item => item.Id).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ShouldIgnoreRequestFamilyGivenInterfaceContract()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              namespace Shop.Common.Features.Orders.Commands;
                              public interface IOrderRequest : IRequestBase;
                              """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Common", [new ApplicationContractAnalyzer(), new ApplicationLayoutContractAnalyzer()],
            [("Features/Orders/Commands/IOrderRequest.cs", source)]);

        // Assert
        Assert.Empty(diagnostics);
    }

    [Theory]
    [InlineData(false, "Price.cs")]
    [InlineData(true, "Price.g.cs")]
    public void ShouldSkipContractPolicyGivenDisabledOrGeneratedSource(bool enabled, string filename)
    {
        // Arrange
        const string source = "public record Price { public int Total => 4; }";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Common", [new ApplicationContractAnalyzer(), new ApplicationLayoutContractAnalyzer()],
            [(filename, source)], enabled: enabled);

        // Assert
        Assert.Empty(diagnostics);
    }
}
