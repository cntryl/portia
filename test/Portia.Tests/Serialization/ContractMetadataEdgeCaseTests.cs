using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cntryl.Portia;

/// <summary>Adversarial contract metadata cases found during the implementation walk.</summary>
public sealed class ContractMetadataEdgeCaseTests
{
    /// <summary>A CLR identity must not collide with another member's distinct JSON wire name.</summary>
    [Fact]
    public void ShouldResolveDeclaredMemberGivenCrossedClrAndJsonNames()
    {
        // Arrange
        var first = new PortiaContractMemberMetadata("First", typeof(string)) { JsonName = "second" };
        var other = new PortiaContractMemberMetadata("Other", typeof(string)) { JsonName = "First" };
        var registry = new PortiaContractMetadataRegistry([
            type => type == typeof(object)
                ? new PortiaContractMetadata(type) { Members = [first, other] }
                : null
        ]);

        // Act
        var result = registry.Member(typeof(object), "First", JsonNamingPolicy.SnakeCaseLower);

        // Assert
        Assert.Same(first, result);
    }

    /// <summary>Integer Range conversion on fractional values cannot advertise literal numeric bounds.</summary>
    [Fact]
    public void ShouldAvoidMisleadingBoundsGivenIntegerRangeOnFractionalValue()
    {
        // Arrange
        var range = new RangeAttribute(1, 10);
        var member = new PortiaContractMemberMetadata("Value", typeof(double)) { Rules = [range] };
        var schema = new JsonObject { ["type"] = "number" };

        // Act
        PortiaJsonConstraints.Apply(schema, member, JsonSerializerOptions.Web);

        // Assert
        Assert.True(range.IsValid(10.4));
        Assert.Null(schema["maximum"]);
        Assert.NotNull(schema["x-range"]);
    }

    /// <summary>A valid astral character must not be rejected by a stronger JSON code-point minimum.</summary>
    [Fact]
    public void ShouldPreserveValidUnicodeGivenUtf16LengthConstraint()
    {
        // Arrange
        const string value = "😀";
        var length = new StringLengthAttribute(3) { MinimumLength = 2 };
        var member = new PortiaContractMemberMetadata("Value", typeof(string)) { Rules = [length] };
        var schema = new JsonObject { ["type"] = "string" };

        // Act
        PortiaJsonConstraints.Apply(schema, member, JsonSerializerOptions.Web);

        // Assert
        Assert.True(length.IsValid(value));
        Assert.True((schema["minLength"]?.GetValue<int>() ?? 0) <= value.EnumerateRunes().Count());
        Assert.Equal(2, schema["x-utf16-minLength"]!.GetValue<int>());
        Assert.Equal(3, schema["maxLength"]!.GetValue<int>());
        Assert.Null(schema["x-portia-utf16-maxLength"]);
    }

    /// <summary>Portable numeric bounds do not need duplicate extension metadata.</summary>
    [Fact]
    public void ShouldUseStandardBoundsGivenFaithfulNumericRange()
    {
        // Arrange
        var member = new PortiaContractMemberMetadata("Value", typeof(int))
        {
            Rules = [new RangeAttribute(1, 10)]
        };
        var schema = new JsonObject { ["type"] = "integer" };

        // Act
        PortiaJsonConstraints.Apply(schema, member, JsonSerializerOptions.Web);

        // Assert
        Assert.Equal(1D, schema["minimum"]!.GetValue<double>());
        Assert.Equal(10D, schema["maximum"]!.GetValue<double>());
        Assert.Null(schema["x-range"]);
    }

    /// <summary>Required strings describe the whitespace rule with standard JSON Schema.</summary>
    [Fact]
    public void ShouldUsePatternGivenRequiredString()
    {
        // Arrange
        var member = new PortiaContractMemberMetadata("Value", typeof(string))
        {
            Rules = [new RequiredAttribute()]
        };
        var schema = new JsonObject { ["type"] = "string" };

        // Act
        PortiaJsonConstraints.Apply(schema, member, JsonSerializerOptions.Web);

        // Assert
        Assert.Equal(PortiaJsonConstraints.RequiredTextPattern, schema["pattern"]!.GetValue<string>());
        Assert.Null(schema["x-portia-reject-whitespace"]);
    }

    /// <summary>Required and regex rules intersect through standard JSON Schema pattern keywords.</summary>
    [Fact]
    public void ShouldIntersectPatternsGivenRequiredRegularExpression()
    {
        // Arrange
        var member = new PortiaContractMemberMetadata("Value", typeof(string))
        {
            Rules = [new RequiredAttribute(), new RegularExpressionAttribute("[A-Z]{2}")]
        };
        var schema = new JsonObject { ["type"] = "string" };

        // Act
        PortiaJsonConstraints.Apply(schema, member, JsonSerializerOptions.Web);

        // Assert
        Assert.Null(schema["pattern"]);
        var patterns = Assert.IsType<JsonArray>(schema["allOf"])
            .Select(item => item!["pattern"]!.GetValue<string>())
            .ToArray();
        Assert.Contains(PortiaJsonConstraints.RequiredTextPattern, patterns);
        Assert.Contains("^(?:(?=([A-Z]{2}))\\1|)(?![\\s\\S])", patterns);
    }

    /// <summary>A declaration without an accessible generated getter cannot silently skip its rules.</summary>
    [Fact]
    public void ShouldRejectConfigurationGivenValidationWithoutValueAccessor()
    {
        // Arrange
        var registry = new PortiaContractMetadataRegistry([
            type => new PortiaContractMetadata(type)
            {
                HasValidation = true,
                Members =
                [
                    new PortiaContractMemberMetadata("Value", typeof(string))
                        { HasValidation = true, Rules = [new RequiredAttribute()] }
                ]
            }
        ]);

        // Act
        var exception = Record.Exception(() => registry.Type(typeof(object)));

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(exception);
        Assert.Contains("Value", failure.Message, StringComparison.Ordinal);
        Assert.Contains("accessor", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>An omission rejected by a value rule is required and has no advertised invalid default.</summary>
    [Fact]
    public void ShouldRequirePresenceGivenDefaultRejectedByRange()
    {
        // Arrange
        var member = new PortiaContractMemberMetadata("Limit", typeof(int))
        {
            HasBindingDefault = true,
            BindingDefaultValue = 0,
            Rules = [new RangeAttribute(1, 10)]
        };
        var schema = new JsonObject { ["type"] = "integer" };

        // Act
        PortiaJsonConstraints.Apply(schema, member, JsonSerializerOptions.Web);
        var required = PortiaJsonConstraints.RequiresPresence(member);

        // Assert
        Assert.True(required);
        Assert.Null(schema["default"]);
    }

    /// <summary>Double conversion and floating JSON formatting cannot publish stronger literal bounds.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ShouldAvoidMisleadingBoundsGivenLossyNumericRangeConversion(int kind)
    {
        // Arrange
        object value = kind switch
        {
            0 => 100.000000000000000001m,
            1 => 0.1f,
            _ => 9_007_199_254_740_993L
        };
        var range = kind switch
        {
            0 => new RangeAttribute(0D, 100D),
            1 => new RangeAttribute(0.100000001D, 1D),
            _ => new RangeAttribute(0D, 9_007_199_254_740_992D)
        };
        var member = new PortiaContractMemberMetadata("Value", value.GetType()) { Rules = [range] };
        var schema = new JsonObject { ["type"] = kind == 2 ? "integer" : "number" };

        // Act
        PortiaJsonConstraints.Apply(schema, member, JsonSerializerOptions.Web);

        // Assert
        Assert.True(range.IsValid(value));
        Assert.Null(schema["minimum"]);
        Assert.Null(schema["maximum"]);
        Assert.NotNull(schema["x-range"]);
    }
}
