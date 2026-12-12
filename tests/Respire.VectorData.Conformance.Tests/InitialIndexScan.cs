using Respire.Search;

namespace Respire.VectorData.Conformance.Tests;

internal static class InitialIndexScan
{
    internal static ValueTask<RespireSearchIndexInfo> GetIndexInfoAsync(RespireClient client, RespireVectorStore store,
        string collectionName, CancellationToken cancellationToken)
        => client.Search.GetIndexInfoAsync(store.IndexName(collectionName), cancellationToken);

    // Vector search can already see every seed while FT.CREATE is still scanning and
    // reindexing documents, so text and filter queries can miss records. Wait for that
    // scan before the upstream fixture checks final vector visibility.
    internal static async Task WaitAsync(RespireClient client, RespireVectorStore store, string collectionName)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Xunit.TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));

        while ((await GetIndexInfoAsync(client, store, collectionName, deadline.Token).ConfigureAwait(false)).Properties["indexing"].Scalar != "0")
        {
            await Task.Delay(20, deadline.Token).ConfigureAwait(false);
        }
    }
}
