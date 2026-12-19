namespace Respire;

internal sealed partial class ClientSideCacheCoordinator
{
    /// <summary>Creates a borrowed view for friend tests; never use it for production coordination.</summary>
    internal TestInspection InspectForTests() => new(this);

    internal readonly ref struct TestInspection(ClientSideCacheCoordinator owner)
    {
        /// <summary>Mutations retaining either a logical caller or native response ownership.</summary>
        internal int ActiveMutationCount => Volatile.Read(ref owner._activeMutations);

        /// <summary>Volatile copy of the number of per-thread request counter cells the cache retains.</summary>
        internal int RequestCounterCellCount => owner._requests.CellCount;

        /// <summary>Copies active key count and allocated map capacity under the mutation gate.</summary>
        internal (int Keys, int Capacity) MutationWriterStorage
        {
            get
            {
                lock (owner._queryLock)
                {
                    return (owner._mutationWriters.Count, owner._mutationWriters.EnsureCapacity(0));
                }
            }
        }

        /// <summary>Borrowed gate used to hold a controlled shared-read admission barrier.</summary>
        /// <remarks>Own an EnterScope lease before inspecting gate-protected state; never dispose the gate.</remarks>
        internal Lock SharedReadGate => owner._sharedReadLock;

        /// <summary>Number of distinct keys retained by pending query dependency leases.</summary>
        internal int PendingQueryDependencyCount
        {
            get
            {
                lock (owner._queryLock)
                {
                    return owner._queryDependencies.Count;
                }
            }
        }

        /// <summary>Counts cleared idle storage under the query gate; the copy grants no rent or return ownership.</summary>
        internal (int Leases, int States, int RetainedDependencies) IdleQueryStorage
        {
            get
            {
                lock (owner._queryLock)
                {
                    return owner._queryStorage.Inspect();
                }
            }
        }
    }
}
