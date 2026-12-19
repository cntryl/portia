namespace Cntryl.Portia;

/// <summary>Bounds the optional route positions that let empty reads skip a source-progress probe.</summary>
sealed class FitzVerifiedPositionCache
{
    internal const int MaximumRoutes = 256;
    internal const int MaximumRouteLength = 512;

    readonly object _gate = new();
    readonly Dictionary<string, LinkedListNode<Position>> _byRoute = [with(StringComparer.Ordinal)];
    readonly LinkedList<Position> _leastToMostRecent = [];

    public void Verify(string route, ulong position)
    {
        if (route.Length > MaximumRouteLength)
            return;

        lock (_gate)
        {
            if (_byRoute.TryGetValue(route, out var existing))
            {
                existing.Value = new Position(existing.Value.Route, Math.Max(existing.Value.Offset, position));
                _leastToMostRecent.Remove(existing);
                _leastToMostRecent.AddLast(existing);
                return;
            }

            if (_byRoute.Count == MaximumRoutes)
            {
                var oldest = _leastToMostRecent.First!;
                _byRoute.Remove(oldest.Value.Route);
                _leastToMostRecent.RemoveFirst();
            }

            var added = _leastToMostRecent.AddLast(new Position(route, position));
            _byRoute.Add(route, added);
        }
    }

    public bool Contains(string route, ulong position)
    {
        if (route.Length > MaximumRouteLength)
            return false;

        lock (_gate)
        {
            if (!_byRoute.TryGetValue(route, out var verified) || position > verified.Value.Offset)
                return false;

            _leastToMostRecent.Remove(verified);
            _leastToMostRecent.AddLast(verified);
            return true;
        }
    }

    readonly record struct Position(string Route, ulong Offset);
}
