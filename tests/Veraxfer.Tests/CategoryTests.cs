using Veraxfer.Engine.Download;
using Xunit;

namespace Veraxfer.Tests;

public class CategoryTests
{
    [Theory]
    [InlineData("report.pdf", FileCategory.Documents)]
    [InlineData("setup.EXE", FileCategory.Software)]
    [InlineData("TiMOS-SR-24.10.R1.bin", FileCategory.Software)]
    [InlineData("data.tar.gz", FileCategory.Archives)]
    [InlineData("photo.HEIC", FileCategory.Media)]
    [InlineData("notes", FileCategory.Other)]
    [InlineData(null, FileCategory.Other)]
    public void Names_pick_the_tab(string? name, FileCategory expected) => Assert.Equal(expected, FileTypes.FromName(name));

    [Fact]
    public void Content_wins_when_it_is_certain()
    {
        Assert.Equal(FileCategory.Software, FileTypes.FromContent("MZ\u0090\0"u8, "holiday.jpg"));
        Assert.Equal(FileCategory.Documents, FileTypes.FromContent("%PDF-1.7"u8, "download"));
        /* A ZIP container: an Office file stays a document, a plain ZIP is an archive. */
        Assert.Equal(FileCategory.Documents, FileTypes.FromContent("PK\u0003\u0004xx"u8, "budget.xlsx"));
        Assert.Equal(FileCategory.Archives, FileTypes.FromContent("PK\u0003\u0004xx"u8, "bundle.dat"));
        Assert.Null(FileTypes.FromContent("hello"u8, "x.txt"));
    }

    [Fact]
    public void A_renamed_program_lands_in_software()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vx-{Guid.NewGuid():N}.jpg");
        File.WriteAllBytes(path, "MZ\u0090\0\u0003\0\0\0"u8.ToArray());
        try { Assert.Equal(FileCategory.Software, FileTypes.FromFile(path)); }
        finally { File.Delete(path); }
    }
}
