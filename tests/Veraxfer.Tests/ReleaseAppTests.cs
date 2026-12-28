using Veraxfer.Engine.Download;
using Veraxfer.Engine.Jobs;
using Veraxfer.Engine.Verify;
using Xunit;

namespace Veraxfer.Tests;

/// <summary>The numbers beside the transfer filters: each is the rows a click on it gives.</summary>
public class TransferFilterTests
{
    private static readonly (FileCategory Category, JobState State, string Name)[] Transfers =
    {
        (FileCategory.Software, JobState.Running, "setup.exe"),
        (FileCategory.Software, JobState.Paused, "tool.exe"),
        (FileCategory.Software, JobState.Failed, "setup-old.exe"),
        (FileCategory.Documents, JobState.Delivering, "report.pdf"),
        (FileCategory.Documents, JobState.PartlyDelivered, "setup guide.pdf"),
        (FileCategory.Archives, JobState.VerificationFailed, "backup.zip"),
        (FileCategory.Archives, JobState.Queued, "logs.zip"),
        (FileCategory.Media, JobState.Completed, "Setup video.mp4"),
    };

    private static int Rows(FileCategory? category, TransferStateFilter state, string search) =>
        Transfers.Count(t => TransferFilter.Shows(t.Category, t.State, t.Name, category, state, search));

    [Fact]
    public void Every_number_is_the_rows_a_click_on_it_gives()
    {
        var categories = Enum.GetValues<FileCategory>().Select(c => (FileCategory?)c).Prepend(null).ToList();
        foreach (var category in categories)
            foreach (var state in Enum.GetValues<TransferStateFilter>())
                foreach (var search in new[] { "", "setup", "nothing like it" })
                {
                    var counts = TransferFilter.Count(Transfers, category, state, search);
                    Assert.Equal(Rows(null, state, search), counts.AllCategories);
                    foreach (var c in Enum.GetValues<FileCategory>()) Assert.Equal(Rows(c, state, search), counts.ByCategory[c]);
                    foreach (var s in Enum.GetValues<TransferStateFilter>()) Assert.Equal(Rows(category, s, search), counts.ByState[s]);
                }
    }

    [Fact]
    public void A_paused_transfer_is_not_active_and_has_its_own_filter()
    {
        var counts = TransferFilter.Count(Transfers, null, TransferStateFilter.Any, "");
        Assert.Equal(2, counts.ByState[TransferStateFilter.Active]);
        Assert.Equal(1, counts.ByState[TransferStateFilter.Paused]);
        Assert.True(counts.AnyPaused);
        Assert.False(TransferFilter.Count(Transfers.Where(t => t.State != JobState.Paused), null, TransferStateFilter.Any, "").AnyPaused);
    }

    [Fact]
    public void The_paused_filter_is_offered_even_when_the_search_hides_what_is_paused()
    {
        var counts = TransferFilter.Count(Transfers, null, TransferStateFilter.Any, "video");
        Assert.Equal(0, counts.ByState[TransferStateFilter.Paused]);
        Assert.True(counts.AnyPaused);
    }

    [Fact]
    public void Every_state_is_under_exactly_one_filter()
    {
        foreach (var state in Enum.GetValues<JobState>())
            Assert.Single(Enum.GetValues<TransferStateFilter>(), f => f != TransferStateFilter.Any && TransferFilter.Is(f, state));
    }

    [Fact]
    public void The_kinds_of_trouble_stay_together()
    {
        var mixed = new[] { JobState.PartlyDelivered, JobState.Failed, JobState.VerificationFailed, JobState.Failed, JobState.PartlyDelivered };
        Assert.Equal(new[] { JobState.Failed, JobState.Failed, JobState.VerificationFailed, JobState.PartlyDelivered, JobState.PartlyDelivered },
            mixed.OrderBy(TransferFilter.TroubleOrder));
    }
}

/// <summary>What a service without its key says names the button that is really on that window.</summary>
public class OnlineCheckWordingTests
{
    [Fact]
    public async Task A_service_without_its_key_points_at_the_Services_button()
    {
        using var http = new HttpClient();
        var settings = new OnlineCheckSettings { KnownFiles = false, Cve = false, Osv = false, MalwareBazaar = true, VirusTotal = true };
        var facts = new FileFacts("a.exe", new string('a', 64), null, null, null, null, null);
        var found = await OnlineChecks.RunAsync(http, facts, settings, _ => null, CancellationToken.None);
        Assert.Equal(2, found.Count);
        Assert.All(found, f =>
        {
            Assert.Equal(CheckVerdict.NotSetUp, f.Verdict);
            Assert.Contains("Services", f.Text, StringComparison.Ordinal);
        });
    }
}
