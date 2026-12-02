using Xunit;

namespace Veraxfer.Tests;

/// <summary>
/// Tests that point VeraXfer's data folder (the process-wide VERAXFER_DATA variable) at a temporary folder.
/// They run one at a time: in parallel, one class would move the folder under another's feet.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AppDataCollection
{
    public const string Name = "VeraXfer data folder";
}
