using System.IO.Compression;
using Sentrychan.Core.MangaLibrary;
using Sentrychan.Core.Models;

namespace Sentrychan.Tests;

public sealed class ChapterNameTests
{
    [Theory]
    // Said outright
    [InlineData("Vol.2 Ch.15", 2d, 15d, null)]
    [InlineData("Volume 3 Chapter 21.5 - The Way Home", 3d, 21.5, null)]
    [InlineData("Some Title - c001 (v01) [Group]", 1d, 1d, "Some Title")]
    [InlineData("Some Title v02 c015 (2020) (Digital) [Group]", 2d, 15d, "Some Title")]
    [InlineData("Some_Title_ch012", null, 12d, "Some Title")]
    [InlineData("Some.Title.c012", null, 12d, "Some Title")]
    [InlineData("Chapter 12 v2", null, 12d, null)]
    [InlineData("Chapter 12b", null, 12.2, null)]
    [InlineData("Chapter 10-5", null, 10.5, null)]
    [InlineData("[Group] Some Title 2 #7", null, 7d, "Some Title 2")]
    [InlineData("Season 2 Episode 14", 2d, 14d, null)]
    [InlineData("第3巻 第12話", 3d, 12d, null)]
    [InlineData("12화", null, 12d, null)]
    // Worked out
    [InlineData("005", null, 5d, null)]
    [InlineData("10.5", null, 10.5, null)]
    [InlineData("Some Title 2 - 05", null, 5d, "Some Title 2")]
    [InlineData("Some Title 05 - The 3 Kings", null, 5d, "Some Title")]
    [InlineData("05 - The 3 Kings", null, 5d, null)]
    [InlineData("100 Rivals 05", null, 5d, "100 Rivals")]
    [InlineData("[Group] Some Title 12v2", null, 12d, "Some Title")]
    [InlineData("Some Title Vol 4", 4d, null, "Some Title")]
    // Not a chapter at all
    [InlineData("Artist Sketches 2023", null, null, null)]
    [InlineData("Gallery 1234567", null, null, null)]
    [InlineData("Three Cats and 2 Dogs Outside", null, null, null)]
    [InlineData("Oneshot", null, null, null)]
    [InlineData("", null, null, null)]
    public void Reads_volume_chapter_and_series(string name, double? volume, double? chapter, string? series)
    {
        var read = ChapterName.Parse(name);
        Assert.Equal((volume, chapter, series), (read.Volume, read.Chapter, read.Series));
    }

    [Fact]
    public void Several_chapters_in_one_file_keep_both_ends()
    {
        var read = ChapterName.Parse("Some Title Ch. 1-5");
        Assert.Equal((1d, 5d), (read.Chapter, read.ChapterEnd));
        Assert.Equal("Chapters 1–5", read.Label);
        Assert.Equal("The Way Home", ChapterName.Parse("Vol. 3 Ch. 21 - The Way Home").Title);
    }

    [Fact]
    public void Order_goes_by_volume_only_when_the_numbers_start_again()
    {
        List<string> Sorted(params string[] names) =>
            ChapterOrder.Sort(names, n => ChapterName.Parse(n).Volume, n => ChapterName.Parse(n).Chapter, n => n);

        Assert.Equal(["v1 c1", "v1 c2", "v2 c1", "v2 c2"], Sorted("v2 c1", "v1 c2", "v2 c2", "v1 c1"));
        // The newest chapters often have no volume yet.
        Assert.Equal(["v1 c1", "v1 c2", "c3", "c10"], Sorted("c10", "v1 c2", "c3", "v1 c1"));
        Assert.Equal(["c2", "Extra", "Extra B"], Sorted("Extra B", "Extra", "c2"));
    }

    [Fact]
    public void Missing_names_the_gaps_and_keeps_quiet_when_the_numbers_are_not_chapters()
    {
        string? Missing(params string[] names) => ChapterOrder.Missing(names.Select(ChapterName.Parse).Select(c => (c.Volume, c.Chapter, c.ChapterEnd)));

        Assert.Equal("4–5, 8", Missing("c1", "c2", "c3", "c6", "c7", "c9"));
        Assert.Null(Missing("c1-5", "c6", "c6.5", "c7"));
        Assert.Null(Missing("c1", "c900"));
        Assert.Null(Missing("v1 c1", "v1 c4", "v2 c1", "v2 c4"));
        Assert.Null(Missing("Oneshot"));
    }

    [Fact]
    public void The_next_chapter_is_the_next_number_from_the_same_group()
    {
        static MangaChapter Ch(double n, string group) => new() { ChapterNumber = $"{n}", ChapterSort = n, ScanlationGroup = group };
        MangaChapter[] list = [Ch(1, "A"), Ch(1, "B"), Ch(2, "B"), Ch(2, "A"), Ch(3, "C")];
        Assert.Equal(3, ChapterOrder.Step(list, 0, +1));
        Assert.Equal(2, ChapterOrder.Step(list, 1, +1));
        Assert.Equal(4, ChapterOrder.Step(list, 3, +1));
        Assert.Equal(-1, ChapterOrder.Step(list, 4, +1));
        Assert.Equal(0, ChapterOrder.Step(list, 3, -1));
        // Albums have no numbers: one after the other.
        Assert.Equal(1, ChapterOrder.Step([new MangaChapter(), new MangaChapter()], 0, +1));
    }

    [Fact]
    public void An_archive_with_a_folder_per_chapter_is_several_chapters()
    {
        var dir = Directory.CreateTempSubdirectory("sentrychan-zip-").FullName;
        try
        {
            string Zip(string name, params string[] entries)
            {
                var path = Path.Combine(dir, name);
                using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
                foreach (var e in entries)
                    using (var s = zip.CreateEntry(e).Open()) s.Write([1, 2, 3]);
                return path;
            }
            var series = Zip("a.cbz", "S/Ch 1/1.jpg", "S/Ch 1/10.jpg", "S/Ch 1/2.jpg", "S/Ch 2/1.jpg", "__MACOSX/S/Ch 2/._1.jpg");
            var parts = ComicArchive.Parts(series);
            Assert.Equal(["Ch 1", "Ch 2"], parts.Select(p => p.Name));
            Assert.Equal(["S/Ch 1/1.jpg", "S/Ch 1/2.jpg", "S/Ch 1/10.jpg"], parts[0].Pages);

            Assert.Equal(2, Assert.Single(ComicArchive.Parts(Zip("b.cbz", "scans/1.jpg", "extras/1.jpg"))).Pages.Count);

            var cache = Path.Combine(dir, "cache");
            Assert.Equal(["0001.jpg", "0002.jpg", "0003.jpg"], ComicArchive.Unpack(series, "S/Ch 1/", cache).Select(Path.GetFileName));
            Assert.Equal(3, ComicArchive.Unpack(series, "S/Ch 1/", cache).Count);
            Assert.NotNull(ComicArchive.Cover(series, cache));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
