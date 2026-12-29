namespace Cntryl.Portia;

// Work of one shard that waits because another pass already waits for the same dependencies. Work with new
// events goes first, but every fourth turn belongs to whatever has waited longest. Each item has one place.
sealed class DispatchLane<T>
{
    const int OldestInterval = 4;

    readonly LinkedList<T> _recent = [];
    readonly LinkedList<T> _waiting = [];
    int _turns;

    internal LinkedListNode<T> Add(T item) => _waiting.AddLast(item);

    /// <summary>Moves an item ahead of the ones without new events. It keeps an earlier place among the recent ones.</summary>
    internal void Promote(LinkedListNode<T> place)
    {
        if (place.List != _waiting)
            return;

        _waiting.Remove(place);
        _recent.AddLast(place);
    }

    internal static void Remove(LinkedListNode<T> place) => place.List?.Remove(place);

    /// <summary>Finds the item whose turn is next. It keeps its place until it is removed.</summary>
    internal LinkedListNode<T>? Next()
    {
        if (_recent.First is not { } recent)
            return _waiting.First;

        if (_waiting.First is not { } oldest || ++_turns < OldestInterval)
            return recent;

        _turns = 0;
        return oldest;
    }
}
