namespace Respire.SignalR.Internal;

/// <summary>Collects the users in some groups, or the groups of a user, while memberships change.</summary>
/// <remarks>A query reads one group or connection at a time, so a membership can move from one not yet read to one
/// already read. Every leave is therefore also recorded in the running queries it matches, before the connection is
/// removed from the group's subscription. A name that applies throughout the read is either read or recorded.</remarks>
internal sealed class GroupQueries
{
    private readonly Lock _gate = new();
    private readonly List<Query> _running = [];

    /// <summary>Starts to record users who leave any of the groups. Call this before the first group is read.</summary>
    public Query StartUsers(string[] groupNames) => Start(new Query(this, groupNames, userId: null));

    /// <summary>Starts to record groups that the user leaves. Call this before the first connection is read.</summary>
    public Query StartGroups(string userId) => Start(new Query(this, groupNames: null, userId));

    /// <summary>Records a member that is about to be removed from the group.</summary>
    public void RecordLeave(string groupName, HubConnectionContext connection)
    {
        lock (_gate)
        {
            foreach (var query in _running)
            {
                query.RecordLeaveLocked(groupName, connection.UserIdentifier);
            }
        }
    }

    private Query Start(Query query)
    {
        lock (_gate)
        {
            _running.Add(query);
        }

        return query;
    }

    internal sealed class Query(GroupQueries owner, string[]? groupNames, string? userId) : IDisposable
    {
        private readonly HashSet<string> _names = new(StringComparer.Ordinal);

        public void AddUsers(List<HubConnectionContext> connections)
        {
            lock (owner._gate)
            {
                foreach (var connection in connections)
                {
                    AddLocked(connection.UserIdentifier);
                }
            }
        }

        public void AddGroups(IEnumerable<string> names)
        {
            lock (owner._gate)
            {
                _names.UnionWith(names);
            }
        }

        /// <summary>Stops recording and returns the names found.</summary>
        public HashSet<string> Complete()
        {
            Dispose();
            return _names;
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                owner._running.Remove(this);
            }
        }

        // The caller holds the owner's gate.
        internal void RecordLeaveLocked(string groupName, string? user)
        {
            if (groupNames is null)
            {
                if (string.Equals(user, userId, StringComparison.Ordinal))
                {
                    _names.Add(groupName);
                }
            }
            else if (groupNames.Contains(groupName, StringComparer.Ordinal))
            {
                AddLocked(user);
            }
        }

        private void AddLocked(string? user)
        {
            if (!string.IsNullOrEmpty(user))
            {
                _names.Add(user);
            }
        }
    }
}
