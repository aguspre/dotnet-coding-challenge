using dotnet.challenge.data.Cache;

namespace dotnet.challenge.tests.Fakes;

/// <summary>
/// Behaves like a remote store: reads are asynchronous and return a copy. Any read-modify-write
/// that is not serialised by the caller loses updates deterministically, instead of only on an
/// unlucky thread schedule.
/// </summary>
public sealed class LatentCache<TKey, TValue> : ISimpleObjectCache<TKey, TValue>
    where TKey : struct
    where TValue : class
{
    private readonly SimpleObjectCache<TKey, TValue> _inner = new();
    private readonly Func<TValue, TValue> _copy;

    public LatentCache(Func<TValue, TValue> copy) => _copy = copy;

    public Task AddAsync(TKey key, TValue value) => _inner.AddAsync(key, _copy(value));

    public Task DeleteAsync(TKey key) => _inner.DeleteAsync(key);

    public async Task<TValue?> GetAsync(TKey key)
    {
        var value = await _inner.GetAsync(key);
        var copy = value is null ? null : _copy(value);
        await Task.Delay(1);
        return copy;
    }

    public async Task<IEnumerable<TValue>> GetAllAsync() =>
        (await _inner.GetAllAsync()).Select(_copy).ToList();

    public Task UpdateAsync(TKey key, TValue value) => _inner.UpdateAsync(key, _copy(value));
}
