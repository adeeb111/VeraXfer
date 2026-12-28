using Veraxfer.Engine.Download;

namespace Veraxfer.Engine.Jobs;

/// <summary>The states the transfer list can be narrowed to.</summary>
public enum TransferStateFilter { Any, Active, Queued, Paused, Done, Attention }

/// <summary>How many rows each choice over the transfer list would show.</summary>
/// <param name="AnyPaused">Something is paused, whatever is chosen: the Paused filter is offered only then.</param>
public sealed record TransferCounts(int AllCategories, IReadOnlyDictionary<FileCategory, int> ByCategory,
    IReadOnlyDictionary<TransferStateFilter, int> ByState, bool AnyPaused);

/// <summary>
/// Which transfers the list shows, and the numbers beside its filters. Both come from the same rule, so a number is
/// always how many rows a click on it gives.
/// </summary>
public static class TransferFilter
{
    /// <summary>Active is what moves now; a paused transfer waits for you and has a filter of its own.</summary>
    public static bool Is(TransferStateFilter filter, JobState state) => filter switch
    {
        TransferStateFilter.Active => state is JobState.Running or JobState.Delivering,
        TransferStateFilter.Queued => state == JobState.Queued,
        TransferStateFilter.Paused => state == JobState.Paused,
        TransferStateFilter.Done => state == JobState.Completed,
        TransferStateFilter.Attention => state is JobState.Failed or JobState.VerificationFailed or JobState.PartlyDelivered,
        _ => true,
    };

    /// <summary>One transfer against everything chosen: kind of file (null: all), state and search text (empty: all).</summary>
    public static bool Shows(FileCategory category, JobState state, string name, FileCategory? wantedCategory, TransferStateFilter wantedState, string search) =>
        (wantedCategory == null || category == wantedCategory) && Is(wantedState, state) && Found(name, search);

    /// <summary>The numbers for the filters as they stand: each is the rows you get by pressing it, with the other choices kept.</summary>
    public static TransferCounts Count(IEnumerable<(FileCategory Category, JobState State, string Name)> transfers,
        FileCategory? wantedCategory, TransferStateFilter wantedState, string search)
    {
        var all = transfers.ToList();
        var found = all.Where(t => Found(t.Name, search)).ToList();
        var inState = found.Where(t => Is(wantedState, t.State)).ToList();
        var inCategory = found.Where(t => wantedCategory == null || t.Category == wantedCategory).ToList();
        return new TransferCounts(inState.Count,
            Enum.GetValues<FileCategory>().ToDictionary(c => c, c => inState.Count(t => t.Category == c)),
            Enum.GetValues<TransferStateFilter>().ToDictionary(f => f, f => inCategory.Count(t => Is(f, t.State))),
            all.Any(t => t.State == JobState.Paused));
    }

    /// <summary>Keeps the kinds of trouble together under Needs attention: failed, then check failed, then partly sent.</summary>
    public static int TroubleOrder(JobState state) => state switch
    {
        JobState.Failed => 0,
        JobState.VerificationFailed => 1,
        JobState.PartlyDelivered => 2,
        _ => 3,
    };

    private static bool Found(string name, string search) => search.Length == 0 || name.Contains(search, StringComparison.OrdinalIgnoreCase);
}
