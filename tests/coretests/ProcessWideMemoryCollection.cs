using Xunit;

namespace LoopDPI.Core.Tests;

/// <summary>
/// Isolates tests that assert process-wide <c>GC.GetTotalAllocatedBytes</c> or
/// <c>GC.GetGCMemoryInfo().TotalCommittedBytes</c> so xUnit runs them sequentially after all parallel collections complete.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessWideMemoryCollection
{
    public const string Name = "ProcessWideMemory";
}
