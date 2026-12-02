using System.Threading;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Consumer;

public sealed class GeneratedRegistrationTests
{
    /// <summary>
    /// Contract facts are generated once, beside the type's JSON metadata; registration code never repeats them, which
    /// once doubled the generated source of a contracts project.
    /// </summary>
    [Fact]
    public void ShouldRegisterFactsOnceGivenValidatedRecordWhenAddingPortia()
    {
        // Arrange
        const string source = """
                              using System.ComponentModel.DataAnnotations;
                              using Cntryl.Portia;
                              using Microsoft.Extensions.DependencyInjection;
                              public sealed record Payload([property: Required] string Name);
                              public static class Composition
                              {
                                  public static PortiaBuilder Compose(IServiceCollection services) => services.AddPortia();
                              }
                              """;

        // Act
        var registration = GeneratorCompilation.GeneratedSource(source, new RegistrationCallInterceptorGenerator());
        var assembly = GeneratorCompilation.Compile(source, new PortiaJsonMetadataGenerator(),
            new RegistrationCallInterceptorGenerator());

        // Assert
        Assert.DoesNotContain("PortiaContractMetadata(", registration, StringComparison.Ordinal);
        Assert.True(GeneratorCompilation.Facts(assembly, "Payload")!.HasValidation);
    }

    [Fact]
    public void ShouldApplyEachBlockOnceGivenRepeatedCallsAndSeparateBuilders()
    {
        // Arrange
        var first = new ServiceCollection().AddPortia();
        var second = new ServiceCollection().AddPortia();
        var key = new object();
        var calls = 0;
        void Register(PortiaBuilder _) => calls++;

        // Act
        _ = first.AddGeneratedRegistrations(key, Register).AddGeneratedRegistrations(key, Register);
        _ = second.AddGeneratedRegistrations(key, Register).AddGeneratedRegistrations(key, Register);

        // Assert
        Assert.Equal(2, calls);
    }

    [Fact]
    public void ShouldRetryBlockGivenRegistrationFailure()
    {
        // Arrange
        var builder = new ServiceCollection().AddPortia();
        var key = new object();
        var attempts = 0;

        void Register(PortiaBuilder _)
        {
            if (++attempts == 1)
                throw new InvalidOperationException("interrupted registration");
        }

        // Act
        var error = Record.Exception(() => builder.AddGeneratedRegistrations(key, Register));
        _ = builder.AddGeneratedRegistrations(key, Register).AddGeneratedRegistrations(key, Register);

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public void ShouldKeepBlocksDistinctGivenValueEqualIdentityObjects()
    {
        // Arrange
        var builder = new ServiceCollection().AddPortia();
        object first = new string('x', 1);
        object second = new string('x', 1);
        var calls = 0;
        void Register(PortiaBuilder _) => calls++;

        // Act
        _ = builder.AddGeneratedRegistrations(first, Register).AddGeneratedRegistrations(second, Register);

        // Assert
        Assert.Equal(2, calls);
    }

    [Fact]
    public void ShouldAllocateNothingGivenCompletedRegistrationBlockWhenRepeated()
    {
        // Arrange
        var builder = new ServiceCollection().AddPortia();
        var key = new object();

        static void Repeat(PortiaBuilder target, object identity, int count)
        {
            for (var index = 0; index < count; index++)
                _ = target.AddGeneratedRegistrations(identity, static _ => { });
        }

        // The test runner reuses worker threads; isolate the per-thread allocation counter and warm the hot path.
        long allocated = 0;
        var measurement = new Thread(() =>
        {
            Repeat(builder, key, 10_000);
            var before = GC.GetAllocatedBytesForCurrentThread();
            Repeat(builder, key, 10_000);
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        });

        // Act
        measurement.Start();
        measurement.Join();

        // Assert
        Assert.Equal(0, allocated);
    }
}
