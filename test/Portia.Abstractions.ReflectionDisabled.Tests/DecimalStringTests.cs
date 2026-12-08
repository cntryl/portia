using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;

namespace Cntryl.Portia;

public sealed class DecimalStringTests
{
    [Theory]
    [InlineData("1.0000000000000000000000000001", null, false, "1.0000000000000000000000000001", true)]
    [InlineData("1.0000000000000000000000000001", null, true, "1.0000000000000000000000000001", false)]
    [InlineData("1.0000000000000000000000000001", null, false, "1", false)]
    [InlineData("0", null, true, "79228162514264337593543950335", true)]
    [InlineData(null, "0", false, "0", true)]
    [InlineData(null, "0", true, "0", false)]
    [InlineData(null, "0", false, "0.0000000000000000000000000001", false)]
    [InlineData(null, "0", true, "-79228162514264337593543950335", true)]
    public void ShouldCompareExactValuesGivenOneSidedRange(
        string? minimum,
        string? maximum,
        bool exclusive,
        string value,
        bool expected
    )
    {
        // Arrange
        var range = new DecimalStringRangeAttribute(minimum, maximum)
        {
            MinimumIsExclusive = minimum is not null && exclusive,
            MaximumIsExclusive = maximum is not null && exclusive
        };
        _ = DecimalString.TryParse(value, out var number);

        // Act
        var accepted = range.IsValid(number);

        // Assert
        Assert.Equal(expected, accepted);
    }

    [Theory]
    [InlineData(null, null, "Specify at least one decimal bound.")]
    [InlineData("", null, "Expected an exact decimal string.")]
    [InlineData(null, "1.00000000000000000000000000001", "Expected an exact decimal string.")]
    [InlineData("2", "1", "The maximum must be at or above the minimum.")]
    public void ShouldRejectInvalidRangeGivenAbsentMalformedOrReversedBounds(string? minimum, string? maximum, string message)
    {
        // Arrange
        Action construct = () => _ = new DecimalStringRangeAttribute(minimum, maximum);

        // Act
        var error = Record.Exception(construct);

        // Assert
        Assert.StartsWith(message, Assert.IsType<ArgumentException>(error).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("79228162514264337593543950335")]
    [InlineData("-79228162514264337593543950335")]
    [InlineData("0.0000000000000000000000000001")]
    public void ShouldRoundTripGivenExactValueWhenUsingGeneratedJson(string text)
    {
        // Arrange
        var type = DecimalStringTestJsonContext.Default.DecimalString;
        var json = "\"" + text + "\"";

        // Act
        var value = JsonSerializer.Deserialize(json, type);
        var roundTrip = JsonSerializer.Serialize(value, type);

        // Assert
        Assert.Equal(json, roundTrip);
        Assert.True(DecimalString.TryParse(text, out var parsed));
        Assert.Equal(parsed, value);
    }

    [Theory]
    [InlineData("79228162514264337593543950336")]
    [InlineData("79228162514264337593543950335.1")]
    [InlineData("0.00000000000000000000000000001")]
    [InlineData("1.00000000000000000000000000001")]
    [InlineData("+1")]
    [InlineData("01")]
    [InlineData("1e0")]
    [InlineData("1.")]
    [InlineData(".1")]
    [InlineData(" 1")]
    public void ShouldRejectGivenUnrepresentableOrInvalidDecimalSpelling(string text)
    {
        // Arrange
        var type = DecimalStringTestJsonContext.Default.DecimalString;
        var json = "\"" + text + "\"";

        // Act
        var parsed = DecimalString.TryParse(text, out _);
        var error = Record.Exception(() => JsonSerializer.Deserialize(json, type));

        // Assert
        Assert.False(parsed);
        Assert.IsType<JsonException>(error);
    }

    [Fact]
    public void ShouldRejectNumberTokenGivenDecimalStringContract()
    {
        // Arrange
        var type = DecimalStringTestJsonContext.Default.DecimalString;

        // Act
        var error = Record.Exception(() => JsonSerializer.Deserialize("1.25", type));

        // Assert
        Assert.IsType<JsonException>(error);
    }
}

[JsonSerializable(typeof(DecimalString))]
sealed partial class DecimalStringTestJsonContext : JsonSerializerContext;
