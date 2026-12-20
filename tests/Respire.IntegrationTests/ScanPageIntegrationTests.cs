using FluentAssertions;
using TUnit.Core;

namespace Respire.IntegrationTests;

[ClassDataSource<RedisTestContainer>(Shared = SharedType.PerTestSession)]
public class ScanPageIntegrationTests(RedisTestContainer fixture)
{
    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task PagesResumeFromStoredCursorsUntilComplete(int protocol)
    {
        await using var owner = await RespireClient.ConnectAsync(
            RespireOptions.Parse(fixture.ConnectionString) with { Protocol = (RespireProtocol)protocol });
        var client = owner.WithKeyPrefix($"scan-page:{Guid.NewGuid():N}:");
        var keys = Enumerable.Range(0, 300).Select(index => $"key:{index:D3}").ToArray();
        var memberNames = Enumerable.Range(0, 300).Select(index => $"member:{index:D3}").ToArray();
        var members = memberNames.Select(member => (RespireValue)member).ToArray();

        foreach (var key in keys)
        {
            await client.Strings.SetAsync(key, "value");
        }

        await client.Sets.AddAsync("set", members);
        await client.SortedSets.AddAsync("zset", members.Select((member, index) => (member, (double)index)).ToArray());

        var keyPages = (IRespireKeyScanPageCommands)client.Keys;
        var setPages = (IRespireSetScanPageCommands)client.Sets;
        var sortedSetPages = (IRespireSortedSetScanPageCommands)client.SortedSets;
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        // Store the cursor as text between pages, as a checkpointed job would.
        var keyCursor = "0";
        var pages = 0;
        // Garnet 2.2.12 ignores COUNT when SCAN has a TYPE filter and returns every match in one page,
        // so filter by type only where the server still pages with it.
        RespireKeyType? keyType = RedisTestContainer.GarnetSelected ? null : RespireKeyType.String;

        do
        {
            var page = await keyPages.ScanPageAsync(keyCursor, "key:*", keyType, 20);
            keyCursor = page.Cursor;
            seenKeys.UnionWith(page.Keys);
            (++pages).Should().BeLessThan(10_000);
        } while (keyCursor != "0");

        pages.Should().BeGreaterThan(1);
        seenKeys.Should().BeEquivalentTo(keys);

        var seenMembers = new HashSet<string>(StringComparer.Ordinal);
        ulong setCursor = 0;

        do
        {
            var page = await setPages.ScanPageAsync("set", setCursor, countHint: 20);
            setCursor = page.Cursor;
            seenMembers.UnionWith(page.Members);
        } while (setCursor != 0);

        seenMembers.Should().BeEquivalentTo(memberNames);

        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        ulong sortedCursor = 0;

        do
        {
            var page = await sortedSetPages.ScanPageAsync("zset", sortedCursor, "member:00*", 20);
            sortedCursor = page.Cursor;

            foreach (var entry in page.Entries)
            {
                scores[entry.Member] = entry.Score;
            }
        } while (sortedCursor != 0);

        scores.Should().HaveCount(10);
        scores["member:007"].Should().Be(7);
    }
}
