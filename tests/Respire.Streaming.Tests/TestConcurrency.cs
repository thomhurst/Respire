using Respire.Streaming.Tests;
using TUnit.Core;
using TUnit.Core.Interfaces;

[assembly: ParallelLimiter<StreamingTestParallelLimit>]

namespace Respire.Streaming.Tests;

// Hosted workers and tests with deadlines compete for CPU and Redis time.
public sealed class StreamingTestParallelLimit : IParallelLimit
{
    public int Limit => 2;
}
