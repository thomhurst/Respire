using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;

namespace Respire.StressTests.Reporting;

/// <summary>
/// The machine, runtime, server and package versions a run measured, recorded in the
/// report and in <c>run-environment.json</c> so results from different rigs are never
/// compared by accident.
/// </summary>
internal sealed class RunEnvironment
{
    public required string Runtime
    {
        get; init;
    }

    public required string OperatingSystem
    {
        get; init;
    }

    public required string CpuModel
    {
        get; init;
    }

    /// <summary>Logical processors this process may run on (respects CPU affinity).</summary>
    public required int ProcessorCount
    {
        get; init;
    }

    /// <summary>Physical cores on the machine; null when the platform does not report them.</summary>
    public required int? PhysicalCoreCount
    {
        get; init;
    }

    public required bool ServerGc
    {
        get; init;
    }

    public required string? RedisVersion
    {
        get; init;
    }

    public required string? RedisImage
    {
        get; init;
    }

    public required string RespireVersion
    {
        get; init;
    }

    public required string StackExchangeRedisVersion
    {
        get; init;
    }

    public static RunEnvironment Capture(string? redisVersion, string? redisImage, string stackExchangeRedisVersion)
    {
        var (cpuModel, physicalCores) = ReadCpuInfo();

        return new RunEnvironment
        {
            Runtime = RuntimeInformation.FrameworkDescription,
            OperatingSystem = RuntimeInformation.OSDescription,
            CpuModel = cpuModel ?? RuntimeInformation.ProcessArchitecture.ToString(),
            ProcessorCount = Environment.ProcessorCount,
            PhysicalCoreCount = physicalCores,
            ServerGc = GCSettings.IsServerGC,
            RedisVersion = redisVersion,
            RedisImage = redisImage,
            RespireVersion = InformationalVersion(typeof(RespireClient)),
            StackExchangeRedisVersion = stackExchangeRedisVersion
        };
    }

    /// <summary>An assembly's informational version without the source-revision suffix.</summary>
    public static string InformationalVersion(Type type)
    {
        var assembly = type.Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "unknown";
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus >= 0 ? version[..plus] : version;
    }

    /// <summary>
    /// Reads the CPU model and physical core count from <c>/proc/cpuinfo</c> on Linux,
    /// counting distinct (physical id, core id) pairs. Other platforms report neither.
    /// </summary>
    private static (string? Model, int? PhysicalCores) ReadCpuInfo()
    {
        const string CpuInfoPath = "/proc/cpuinfo";

        if (!File.Exists(CpuInfoPath))
        {
            return (null, null);
        }

        string? model = null;
        var cores = new HashSet<(string Package, string Core)>();
        var package = "0";

        foreach (var line in File.ReadLines(CpuInfoPath))
        {
            var separator = line.IndexOf(':', StringComparison.Ordinal);

            if (separator < 0)
            {
                continue;
            }

            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();

            switch (key)
            {
                case "model name":
                    model ??= value;
                    break;
                case "physical id":
                    package = value;
                    break;
                case "core id":
                    _ = cores.Add((package, value));
                    break;
            }
        }

        return (model, cores.Count > 0 ? cores.Count : null);
    }
}
