namespace Cntryl.Portia;

/// <summary>
///     Verifies the short forms of an expected failure: a <see cref="RequestError" /> factory per kind, and
///     an implicit conversion from an error or a value to the matching <see cref="Result" />. They exist so a
///     rejection is one call rather than a nested constructor, and so an application never needs its own
///     <c>Failure</c> helper to say the same thing.
/// </summary>
public sealed class ResultConversionTests
{
    /// <summary>Each factory produces an error of its own kind and defaults to a permanent failure.</summary>
    /// <param name="kind">The kind the factory stands for.</param>
    [Theory]
    [InlineData(RequestErrorKind.Validation)]
    [InlineData(RequestErrorKind.Unauthorized)]
    [InlineData(RequestErrorKind.Forbidden)]
    [InlineData(RequestErrorKind.NotFound)]
    [InlineData(RequestErrorKind.Conflict)]
    public void ShouldCreateErrorGivenRequestedKind(RequestErrorKind kind)
    {
        // Arrange
        const string message = "The operation was rejected.";

        // Act
        var error = Create(kind, message);

        // Assert
        Assert.Equal(kind, error.Kind);
        Assert.Equal("The operation was rejected.", error.Message);
        Assert.False(error.IsTransient);
    }

    /// <summary>A factory still carries the transient flag through to the error.</summary>
    [Fact]
    public void ShouldCarryTransientFlagGivenTransientFactoryArgument()
    {
        // Arrange
        const string message = "Operations are paused.";

        // Act
        var error = RequestError.Conflict(message, isTransient: true);

        // Assert
        Assert.True(error.IsTransient);
    }

    /// <summary>A factory applies the same message rule as the constructor.</summary>
    [Fact]
    public void ShouldRejectMessageGivenBlankFactoryMessage()
    {
        // Arrange
        const string blank = " ";

        // Act
        var exception = Record.Exception(() => RequestError.Validation(blank));

        // Assert
        _ = Assert.IsType<ArgumentException>(exception);
    }

    /// <summary>An error converts to a failed no-value result carrying that same error.</summary>
    [Fact]
    public void ShouldConvertToFailedResultGivenError()
    {
        // Arrange
        var error = RequestError.NotFound("The account is not open.");

        // Act
        Result result = error;

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Same(error, result.Error);
    }

    /// <summary>An error converts to a failed value result carrying that same error.</summary>
    [Fact]
    public void ShouldConvertToFailedValueResultGivenError()
    {
        // Arrange
        var error = RequestError.Forbidden("The actor cannot access this account.");

        // Act
        Result<int> result = error;

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Same(error, result.Error);
    }

    /// <summary>A synchronous handler can return an already completed failure through its async contract.</summary>
    [Fact]
    public async Task ShouldCompleteValueTaskGivenExpectedFailure()
    {
        // Arrange
        var error = RequestError.Unavailable("The projection is rebuilding.");

        // Act
        var task = error.ToValueTask<int>();
        var result = await task;

        // Assert
        Assert.True(task.IsCompletedSuccessfully);
        Assert.Same(error, result.Error);
    }

    /// <summary>A caller may drop a typed value while preserving the operation's outcome.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldRetainOutcomeGivenTypedResult(bool accepted)
    {
        // Arrange
        var denial = RequestError.Conflict("The account already exists.");
        var result = accepted ? Result<int>.Success(12) : Result<int>.Failure(denial);

        // Act
        var outcome = result.WithoutValue();

        // Assert
        Assert.Equal(accepted, outcome.IsSuccess);
        Assert.Same(accepted ? null : denial, outcome.Error);
    }

    /// <summary>A value converts to a successful value result.</summary>
    [Fact]
    public void ShouldConvertToSuccessfulResultGivenValue()
    {
        // Arrange
        const string value = "savings";

        // Act
        Result<string> result = value;

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal("savings", result.Value);
    }

    /// <summary>A method returning a result can return either side without naming the result type.</summary>
    [Fact]
    public void ShouldReturnEitherSideGivenValidOrInvalidAmount()
    {
        // Arrange
        const int validAmount = 5;
        const int invalidAmount = -1;

        // Act
        var success = Open(validAmount);
        var failure = Open(invalidAmount);

        // Assert
        Assert.True(success.IsSuccess);
        Assert.Equal(RequestErrorKind.Validation, failure.Error!.Kind);
    }

    static Result<int> Open(int amount) => amount < 0
        ? RequestError.Validation("The opening balance cannot be negative.")
        : amount;

    static RequestError Create(RequestErrorKind kind, string message) => kind switch
    {
        RequestErrorKind.Validation => RequestError.Validation(message),
        RequestErrorKind.Unauthorized => RequestError.Unauthorized(message),
        RequestErrorKind.Forbidden => RequestError.Forbidden(message),
        RequestErrorKind.NotFound => RequestError.NotFound(message),
        RequestErrorKind.Conflict => RequestError.Conflict(message),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
