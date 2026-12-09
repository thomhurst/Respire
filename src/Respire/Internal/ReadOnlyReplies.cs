using Respire.Protocol;

namespace Respire.Internal;

/// <summary>Recognizes replies that show a write reached a replica, such as a demoted primary.</summary>
internal static class ReadOnlyReplies
{
    /// <summary>
    /// Returns whether <paramref name="response"/> reports <c>READONLY</c>. Ordinary collection
    /// reads cannot carry per-command errors, so only transactions and scripts are walked.
    /// </summary>
    internal static bool Indicates(string? operation, in RespValue response)
    {
        if (response.IsError)
        {
            return IsReadOnlyError(in response);
        }

        return operation is "MULTI/EXEC" or "EXEC" or "EVAL" or "EVALSHA" or "EVAL_RO" or "EVALSHA_RO" or "FCALL" or "FCALL_RO"
            && Contains(in response);
    }

    internal static bool Contains(in RespValue reply)
    {
        if (reply.IsError)
        {
            return IsReadOnlyError(in reply);
        }

        if (reply.AsArray().IsEmpty)
        {
            return false;
        }
        // The parser accepts arbitrary nesting. Flat replies need no allocation;
        // Every aggregate exposes elements through AsArray; maps include keys and values.
        // Nested aggregates retain only the parents with unvisited siblings.
        Stack<(RespValue Parent, int NextIndex)>? parents = null;
        var current = reply;
        var index = 0;

        while (true)
        {
            var elements = current.AsArray();

            if (index == elements.Length)
            {
                if (parents is null || !parents.TryPop(out var parent))
                {
                    return false;
                }

                (current, index) = parent;
                continue;
            }

            var element = elements[index++];

            if (element.IsError && IsReadOnlyError(in element))
            {
                return true;
            }

            if (element.AsArray().IsEmpty)
            {
                continue;
            }

            if (index < elements.Length)
            {
                (parents ??= new()).Push((current, index));
            }

            current = element;
            index = 0;
        }
    }

    private static bool IsReadOnlyError(in RespValue reply)
    {
        var error = reply.GetErrorMessage();
        return error == "READONLY" || error.StartsWith("READONLY ", StringComparison.Ordinal);
    }
}
