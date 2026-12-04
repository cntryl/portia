using System.Collections.ObjectModel;

namespace Cntryl.Portia.Testing;

/// <summary>Owns a test's external resources and the settings shared by its hosts.</summary>
public sealed class TestResources : IAsyncDisposable
{
    readonly Lock _gate = new();
    readonly List<IAsyncDisposable> _owned = [];
    readonly Dictionary<string, string> _settings = [with(StringComparer.OrdinalIgnoreCase)];
    bool _sealed;
    Task? _disposal;

    /// <summary>Creates an empty resource collection for one test.</summary>
    public TestResources() => Settings = new ReadOnlyDictionary<string, string>(_settings);

    /// <summary>Gets the settings contributed by resources during setup.</summary>
    public IReadOnlyDictionary<string, string> Settings { get; }

    /// <summary>Transfers ownership to this test. Resources are disposed in reverse registration order.</summary>
    public T Own<T>(T resource) where T : class, IAsyncDisposable
    {
        ArgumentNullException.ThrowIfNull(resource);

        lock (_gate)
        {
            EnsureConfiguring();

            if (_owned.Any(item => ReferenceEquals(item, resource)))
                throw new InvalidOperationException("This test already owns the resource.");

            _owned.Add(resource);
            return resource;
        }
    }

    /// <summary>Supplies a default host setting for a test resource.</summary>
    public void AddSetting(string key, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);

        lock (_gate)
        {
            EnsureConfiguring();

            if (!_settings.TryAdd(key, value))
                throw new InvalidOperationException($"A test resource already supplies setting '{key}'.");
        }
    }

    /// <summary>Gets the single registered resource of the requested type.</summary>
    public T Get<T>() where T : class, IAsyncDisposable
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null, this);
            using var matches = _owned.OfType<T>().GetEnumerator();

            if (!matches.MoveNext())
                throw new InvalidOperationException($"This test does not own a resource of type '{typeof(T).Name}'.");

            var resource = matches.Current;

            if (matches.MoveNext())
                throw new InvalidOperationException($"This test owns multiple resources of type '{typeof(T).Name}'.");

            return resource;
        }
    }

    internal void Seal()
    {
        lock (_gate)
        {
            EnsureConfiguring();
            _sealed = true;
        }
    }

    void EnsureConfiguring()
    {
        ObjectDisposedException.ThrowIf(_disposal is not null, this);

        if (_sealed)
            throw new InvalidOperationException("Register test resources and settings during setup.");
    }

    /// <summary>Disposes all owned resources and reports cleanup failures.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
            return new ValueTask(_disposal ??= DisposeCoreAsync());
    }

    async Task DisposeCoreAsync()
    {
        await Task.Yield();
        List<Exception> failures = [];

        for (var index = _owned.Count - 1; index >= 0; index--)
            await TestCleanup.DisposeAsync(_owned[index], failures).ConfigureAwait(false);

        TestCleanup.ThrowIfFailed(failures);
    }
}
