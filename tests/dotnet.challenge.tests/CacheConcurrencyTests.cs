using dotnet.challenge.data.Cache;

namespace dotnet.challenge.tests;

public class CacheConcurrencyTests
{
    private sealed record Item(int Value);

    [Fact]
    public async Task ParallelWritesAndReads_LoseNothing()
    {
        var cache = new SimpleObjectCache<Guid, Item>();
        var keys = Enumerable.Range(0, 20_000).Select(_ => Guid.NewGuid()).ToArray();

        await Parallel.ForEachAsync(keys, async (key, _) =>
        {
            await cache.AddAsync(key, new Item(1));
            await cache.UpdateAsync(key, new Item(2));

            if (key.GetHashCode() % 500 == 0)
            {
                (await cache.GetAllAsync()).Count().Should().BePositive();
            }
        });

        var values = (await cache.GetAllAsync()).ToList();
        values.Should().HaveCount(keys.Length);
        values.Should().OnlyContain(item => item.Value == 2);
    }

    // The expiry scan relies on this: values stored before a read starts are never skipped,
    // even while other writes force the dictionary to grow.
    [Fact]
    public async Task GetAll_DuringWrites_ReturnsEveryExistingValueOnce()
    {
        var cache = new SimpleObjectCache<Guid, Item>();
        var existing = Enumerable.Range(1, 1_000).Select(i => new Item(i)).ToArray();
        foreach (var item in existing)
        {
            await cache.AddAsync(Guid.NewGuid(), item);
        }

        var writer = Task.Run(async () =>
        {
            for (var i = 0; i < 100_000; i++)
            {
                await cache.AddAsync(Guid.NewGuid(), new Item(0));
            }
        });

        do
        {
            var seen = (await cache.GetAllAsync()).Where(item => item.Value > 0).ToList();

            seen.Should().HaveCount(existing.Length).And.OnlyHaveUniqueItems();
        }
        while (!writer.IsCompleted);

        await writer;
    }

    [Fact]
    public async Task Update_UnknownKey_DoesNotInsert()
    {
        var cache = new SimpleObjectCache<Guid, Item>();

        await cache.UpdateAsync(Guid.NewGuid(), new Item(1));

        (await cache.GetAllAsync()).Should().BeEmpty();
    }
}
