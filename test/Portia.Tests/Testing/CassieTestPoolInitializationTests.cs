using Cntryl.Cassie;
using Cntryl.Cassie.Connection;
using Cntryl.Portia.Cassie.Testing;

namespace Cntryl.Portia;

/// <summary>Checks uncertain schema creation without deleting resources of unknown ownership.</summary>
public sealed class CassieTestPoolInitializationTests
{
    const string ConnectionString = "Host=127.0.0.1;Port=1;Database=postgres;Username=root;SSL Mode=Disable";

    /// <summary>Failure to remove a pool's schemas invalidates the owned server during teardown.</summary>
    [Fact]
    public async Task ShouldInvalidateServerGivenPoolTeardownFailure()
    {
        // Arrange
        var cleanupFailure = new IOException("schema cleanup failed");
        var invalidated = 0;
        ValueTask Execute(CassieDataSource _, string sql, CancellationToken ct) =>
            sql.StartsWith("DROP SCHEMA ", StringComparison.Ordinal)
                ? ValueTask.FromException(cleanupFailure)
                : ValueTask.CompletedTask;
        var pool = await CassieTestPool.CreateCoreAsync(ConnectionString, 1,
            static (_, _) => ValueTask.CompletedTask, static (_, _) => ValueTask.CompletedTask,
            _ => { invalidated++; return ValueTask.CompletedTask; }, Execute, TestContext.Current.CancellationToken);

        // Act
        var actual = await Record.ExceptionAsync(() => pool.DisposeAsync().AsTask());

        // Assert
        var aggregate = Assert.IsType<AggregateException>(actual);
        Assert.Contains(cleanupFailure, aggregate.InnerExceptions);
        Assert.Equal(1, invalidated);
    }

    /// <summary>A failed cleanup of a confirmed schema also invalidates the owned server.</summary>
    [Fact]
    public async Task ShouldInvalidateServerGivenSchemaCleanupFailure()
    {
        // Arrange
        var initialFailure = new IOException("schema initialization failed");
        var cleanupFailure = new IOException("schema cleanup failed");
        var invalidated = 0;
        ValueTask Execute(CassieDataSource _, string sql, CancellationToken ct) =>
            sql.StartsWith("DROP SCHEMA ", StringComparison.Ordinal)
                ? ValueTask.FromException(cleanupFailure)
                : ValueTask.CompletedTask;

        // Act
        var actual = await Record.ExceptionAsync(() => CassieTestPool.CreateCoreAsync(ConnectionString, 1,
            (_, _) => ValueTask.FromException(initialFailure), static (_, _) => ValueTask.CompletedTask,
            _ => { invalidated++; return ValueTask.CompletedTask; }, Execute, TestContext.Current.CancellationToken));

        // Assert
        var aggregate = Assert.IsType<AggregateException>(actual);
        Assert.Contains(initialFailure, aggregate.InnerExceptions);
        Assert.Contains(cleanupFailure, aggregate.InnerExceptions);
        Assert.Equal(1, invalidated);
    }

    /// <summary>Invalidation is attempted even when schema creation was canceled.</summary>
    [Fact]
    public async Task ShouldInvalidateServerGivenCanceledSchemaCreation()
    {
        // Arrange
        using var canceled = new CancellationTokenSource();
        var invalidated = false;
        var invalidationToken = default(CancellationToken);
        ValueTask Execute(CassieDataSource _, string sql, CancellationToken ct)
        {
            canceled.Cancel();
            return ValueTask.FromException(new OperationCanceledException(canceled.Token));
        }

        // Act
        var actual = await Record.ExceptionAsync(() => CassieTestPool.CreateCoreAsync(ConnectionString, 1,
            static (_, _) => ValueTask.CompletedTask, static (_, _) => ValueTask.CompletedTask,
            ct => { invalidated = true; invalidationToken = ct; return ValueTask.CompletedTask; }, Execute, canceled.Token));

        // Assert
        Assert.IsType<OperationCanceledException>(actual);
        Assert.True(invalidated);
        Assert.False(invalidationToken.IsCancellationRequested);
    }

    /// <summary>Failure to invalidate an uncertain server is surfaced alongside the creation failure.</summary>
    [Fact]
    public async Task ShouldReportInvalidationFailureGivenUnknownSchemaCreation()
    {
        // Arrange
        var original = new IOException("creation acknowledgment lost");
        var cleanup = new IOException("server destruction failed");

        // Act
        var actual = await Record.ExceptionAsync(() => CassieTestPool.CreateCoreAsync(ConnectionString, 1,
            static (_, _) => ValueTask.CompletedTask, static (_, _) => ValueTask.CompletedTask,
            _ => ValueTask.FromException(cleanup), (_, _, _) => ValueTask.FromException(original),
            TestContext.Current.CancellationToken));

        // Assert
        var aggregate = Assert.IsType<AggregateException>(actual);
        Assert.Equal(2, aggregate.InnerExceptions.Count);
        Assert.Same(original, Assert.IsType<InvalidOperationException>(aggregate.InnerExceptions[0]).InnerException);
        var error = Assert.IsType<InvalidOperationException>(aggregate.InnerExceptions[1]);
        Assert.Contains("do not reuse", error.Message, StringComparison.Ordinal);
        Assert.Same(cleanup, error.InnerException);
    }

    /// <summary>An unknown creation outcome invalidates the owned server instead of dropping an unproven schema.</summary>
    [Fact]
    public async Task ShouldInvalidateServerGivenUnknownSchemaCreation()
    {
        // Arrange
        var statements = new List<string>();
        var original = new IOException("creation acknowledgment lost");
        var invalidated = 0;
        ValueTask Execute(CassieDataSource _, string sql, CancellationToken ct)
        {
            statements.Add(sql);
            return ValueTask.FromException(original);
        }

        // Act
        var actual = await Record.ExceptionAsync(() => CassieTestPool.CreateCoreAsync(ConnectionString, 1,
            static (_, _) => ValueTask.CompletedTask, static (_, _) => ValueTask.CompletedTask,
            _ => { invalidated++; return ValueTask.CompletedTask; }, Execute, TestContext.Current.CancellationToken));

        // Assert
        var error = Assert.IsType<InvalidOperationException>(actual);
        Assert.Same(original, error.InnerException);
        Assert.Equal(1, invalidated);
        Assert.Single(statements);
        Assert.StartsWith("CREATE SCHEMA ", statements[0], StringComparison.Ordinal);
    }

    /// <summary>Only confirmed schemas are dropped before invalidating an uncertain server.</summary>
    [Fact]
    public async Task ShouldDropOnlyConfirmedSchemaGivenLaterUnknownCreation()
    {
        // Arrange
        var statements = new List<string>();
        var created = 0;
        var invalidated = 0;
        ValueTask Execute(CassieDataSource _, string sql, CancellationToken ct)
        {
            statements.Add(sql);

            if (sql.StartsWith("CREATE SCHEMA ", StringComparison.Ordinal) && ++created == 2)
                return ValueTask.FromException(new IOException("creation acknowledgment lost"));

            return ValueTask.CompletedTask;
        }

        // Act
        var failure = await Record.ExceptionAsync(() => CassieTestPool.CreateCoreAsync(ConnectionString, 2,
            static (_, _) => ValueTask.CompletedTask, static (_, _) => ValueTask.CompletedTask,
            _ => { invalidated++; return ValueTask.CompletedTask; }, Execute, TestContext.Current.CancellationToken));

        // Assert
        Assert.IsType<InvalidOperationException>(failure);
        Assert.Equal(1, invalidated);
        Assert.Equal(3, statements.Count);
        var firstSchema = statements[0]["CREATE SCHEMA ".Length..];
        Assert.Equal("DROP SCHEMA " + firstSchema + " CASCADE", statements[2]);
    }

    /// <summary>A confirmed duplicate schema is not owned and does not require invalidating the server.</summary>
    [Fact]
    public async Task ShouldPreserveExistingSchemaGivenDuplicateCreation()
    {
        // Arrange
        var statements = new List<string>();
        var duplicate = new CassieException("schema already exists", "42P06");
        var invalidated = 0;
        ValueTask Execute(CassieDataSource _, string sql, CancellationToken ct)
        {
            statements.Add(sql);
            return ValueTask.FromException(duplicate);
        }

        // Act
        var actual = await Record.ExceptionAsync(() => CassieTestPool.CreateCoreAsync(ConnectionString, 1,
            static (_, _) => ValueTask.CompletedTask, static (_, _) => ValueTask.CompletedTask,
            _ => { invalidated++; return ValueTask.CompletedTask; }, Execute, TestContext.Current.CancellationToken));

        // Assert
        var error = Assert.IsType<InvalidOperationException>(actual);
        Assert.Same(duplicate, error.InnerException);
        Assert.Equal(0, invalidated);
        Assert.Single(statements);
    }
}
