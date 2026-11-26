using System.Collections.Concurrent;

namespace dotnet.challenge.data.Cache;

/// <summary>
/// Each operation is atomic on its own. Callers that need to combine several must synchronise
/// themselves, since only they know which operations belong together.
/// </summary>
public class SimpleObjectCache<TKey, TValue> : ISimpleObjectCache<TKey, TValue>
    where TKey : struct
    where TValue : class
{
    private readonly ConcurrentDictionary<TKey, TValue> _store = new();

    public Task AddAsync(TKey key, TValue value)
    {
        _store[key] = value;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(TKey key)
    {
        _store.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public Task<TValue?> GetAsync(TKey key)
    {
        _store.TryGetValue(key, out var value);
        return Task.FromResult(value);
    }

    public Task<IEnumerable<TValue>> GetAllAsync()
    {
        // Iterate entries directly instead of .Values to avoid locking the whole dictionary.
        // Not copied, to keep scans cheap: it is read while enumerating and is not a snapshot.
        IEnumerable<TValue> values = _store.Select(pair => pair.Value);
        return Task.FromResult(values);
    }

    public Task UpdateAsync(TKey key, TValue value)
    {
        // Replace only if the key exists, without a window in which a concurrent delete
        // could be undone.
        while (_store.TryGetValue(key, out var current) && !_store.TryUpdate(key, value, current))
        {
        }

        return Task.CompletedTask;
    }
}
