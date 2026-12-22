namespace MediaWizz.Tests;

public class ExplorerColumnsTests
{
    [Theory]
    [InlineData("prop:0(34)System.ItemNameDisplay;0System.Size;1System.DateCreated;1System.Keywords;1System.Title",
        "prop:0(34)System.ItemNameDisplay;0System.Size;0(30)System.Keywords;1System.DateCreated;1System.Title")]
    [InlineData("prop:0System.ItemNameDisplay;0System.Media.Duration", "prop:0System.ItemNameDisplay;0System.Media.Duration;0(30)System.Keywords")]
    [InlineData("prop:0System.ItemNameDisplay;0(12)System.Keywords;1System.Title", "prop:0System.ItemNameDisplay;0(12)System.Keywords;1System.Title")]
    [InlineData("something else", "something else")]
    public void Default_columns(string before, string after)
    {
        Assert.Equal(after, ExplorerColumns.AddTo(before));
        Assert.Equal(after, ExplorerColumns.AddTo(after));
    }

    /// <summary>Name and size, as Windows 11 stores them.</summary>
    private static readonly byte[] View = Convert.FromHexString(
        "00000000000000000000000000000000FDDFDFFD100000000000000000000000" + "0200000018000000"
        + "30F125B7EF471A10A5F102608C9EEBAC0A000000B4000000" + "30F125B7EF471A10A5F102608C9EEBAC0C0000005A000000");

    [Fact]
    public void Saved_columns()
    {
        var with = ExplorerColumns.AddTo(View)!;
        Assert.Equal((View.Length + 24, 3), (with.Length, with[32]));
        Assert.Equal("E0859FF2F94F6810AB9108002B27B3D905000000DC000000", Convert.ToHexString(with[^24..]));
        Assert.Null(ExplorerColumns.AddTo(with));
        Assert.Equal(View, ExplorerColumns.RemoveFrom(with));
        Assert.Null(ExplorerColumns.RemoveFrom(View));
    }

    [Fact]
    public void Unknown_formats_are_left_alone()
    {
        Assert.Null(ExplorerColumns.AddTo([]));
        Assert.Null(ExplorerColumns.AddTo(View[..^1]));
        Assert.Null(ExplorerColumns.AddTo([.. View, 0]));
        var other = (byte[])View.Clone();
        other[16] = 0;
        Assert.Null(ExplorerColumns.AddTo(other));
        Assert.Null(ExplorerColumns.RemoveFrom(other));
    }

    [Theory]
    [InlineData("prop:System.Size", false, "prop:System.Keywords;System.Size")]
    [InlineData("prop:System.PropGroup.Description;System.Title", true, "prop:System.PropGroup.Description;System.Keywords;System.Title")]
    [InlineData("prop:System.Size;System.Keywords", false, "prop:System.Size;System.Keywords")]
    public void Detail_lists(string before, bool full, string after) => Assert.Equal(after, ExplorerColumns.AddToDetails(before, full));
}
