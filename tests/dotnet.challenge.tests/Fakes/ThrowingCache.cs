using dotnet.challenge.data.Cache;

namespace dotnet.challenge.tests.Fakes;

public sealed class ThrowingCache<TKey, TValue> : ISimpleObjectCache<TKey, TValue>
    where TKey : struct
    where TValue : class
{
    public const string FailureMessage = "The store is unavailable.";

    public Task AddAsync(TKey key, TValue value) => throw Failure();

    public Task DeleteAsync(TKey key) => throw Failure();

    public Task<TValue?> GetAsync(TKey key) => throw Failure();

    public Task<IEnumerable<TValue>> GetAllAsync() => throw Failure();

    public Task UpdateAsync(TKey key, TValue value) => throw Failure();

    private static InvalidOperationException Failure() => new(FailureMessage);
}
