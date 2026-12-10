using global::Respire;
using Microsoft.Extensions.Configuration;

namespace Respire.DependencyInjection;

internal static partial class RespireConfiguration
{
    /// <summary>
    /// Reads failover group settings and one <see cref="RespireFailoverCandidate"/> per <c>Candidates</c> entry.
    /// A candidate's <c>ConnectionString</c> is parsed first, then its other keys overlay it like a client section.
    /// </summary>
    internal static (List<RespireFailoverCandidate> Candidates, RespireFailoverGroupOptions Options) ApplyFailoverGroup(
        IConfigurationSection section)
    {
        var defaults = new RespireFailoverGroupOptions();
        var options = defaults with
        {
            ProbeInterval = section.GetValue("ProbeInterval", defaults.ProbeInterval),
            ProbeTimeout = section.GetValue("ProbeTimeout", defaults.ProbeTimeout),
            FailureThreshold = section.GetValue("FailureThreshold", defaults.FailureThreshold),
            CircuitOpenDuration = section.GetValue("CircuitOpenDuration", defaults.CircuitOpenDuration),
            FailbackGracePeriod = section.GetValue("FailbackGracePeriod", defaults.FailbackGracePeriod),
            RetryPolicy = RetryPolicy(section.GetSection("RetryPolicy"), defaults.RetryPolicy),
        };
        var candidates = new List<RespireFailoverCandidate>();

        foreach (var candidate in GetArraySection(section, "Candidates").GetChildren())
        {
            var connectionString = candidate["ConnectionString"];
            var candidateOptions = string.IsNullOrWhiteSpace(connectionString)
                ? new RespireOptions()
                : RespireOptions.ParseUnvalidated(connectionString);
            candidates.Add(new RespireFailoverCandidate(
                Apply(candidate, candidateOptions), candidate.GetValue("Priority", 0)));
        }

        return (candidates, options);
    }
}
