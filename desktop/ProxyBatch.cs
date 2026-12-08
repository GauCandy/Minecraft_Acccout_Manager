namespace MinecraftSessionTool;

// One worker owns one proxy for the whole batch; no proxy can be shared by workers.
internal static class ProxyBatch
{
    internal static async Task RunAsync<T>(IEnumerable<T> items, IEnumerable<string> proxies,
        Func<T, string?, CancellationToken, Task> action, CancellationToken token)
    {
        var queue = new System.Collections.Concurrent.ConcurrentQueue<T>(items);
        var lanes = proxies.Distinct(StringComparer.Ordinal).Cast<string?>().ToList();
        if (lanes.Count == 0) lanes.Add(null);
        async Task Worker(string? proxy)
        {
            while (!token.IsCancellationRequested && queue.TryDequeue(out var item))
                await action(item, proxy, token);
        }
        await Task.WhenAll(lanes.Take(queue.Count).Select(Worker));
    }
}
