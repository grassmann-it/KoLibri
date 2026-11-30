using KoLibri.Core.Spiel;
using Xunit;

namespace KoLibri.Core.Tests;

public sealed class DropTrackerTests
{
    [Theory]
    [InlineData("You acquire <b>2 334 scrolls</b>", "334 scroll", "334 scrolls", 2)]
    [InlineData("You acquire items: <b>334 scrolls (2)</b>", "334 scroll", "334 scrolls", 2)]
    [InlineData("You acquire an item: <b>334 scroll</b>", "334 scroll", "334 scroll", 1)]
    [InlineData("You acquire <b>3 31337 scrolls</b>", "31337 scroll", "31337 scrolls", 3)]
    [InlineData("You acquire <b>31337 scrolls (2)</b>", "31337 scroll", "31337 scrolls", 2)]
    [InlineData("You acquire an item: <b>31337 scroll</b>", "31337 scroll", "31337 scroll", 1)]
    [InlineData("You acquire <b>2 11-leaf clovers</b>", "11-leaf clover", "11-leaf clovers", 2)]
    [InlineData("You acquire items: <b>11-leaf clovers (3)</b>", "11-leaf clover", "11-leaf clovers", 3)]
    [InlineData("You acquire an item: <b>11-leaf clover</b>", "11-leaf clover", "11-leaf clover", 1)]
    public void ReadDrops_and_CountOf_preserve_numeric_item_names(string html, string item, string dropName, int quantity)
    {
        var drops = DropTracker.ReadDrops(html);

        var drop = Assert.Single(drops);
        Assert.Equal((dropName, quantity), (drop.ItemName, drop.Quantity));
        Assert.Equal(quantity, DropTracker.CountOf(drops, item));
    }
}
