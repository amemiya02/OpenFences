using OpenFences.Core;

namespace OpenFences.Tests;

/// <summary>Selecting, moving around and pointing in a fence.</summary>
public class FenceInputTests
{
    private static readonly string[] Items = ["a", "b", "c", "d", "e", "f"];

    private static Selection New(params int[] selected)
    {
        var s = new Selection();
        s.Show(Items);
        foreach (int i in selected) s.Toggle(i);
        return s;
    }

    private static string Of(Selection s) => string.Concat(Items.Select(i => s.Contains(i) ? i : ""));

    /// <summary>Up to 0.2.0 everything stayed selected, and Delete then removed all of it.</summary>
    [Fact]
    public void An_arrow_key_after_select_all_leaves_one_item_selected()
    {
        var s = New();
        s.All();
        s.MoveTo(2, ctrl: false, shift: false);
        Assert.Equal("c", Of(s));
        Assert.Equal(2, s.Focus);
    }

    [Fact]
    public void Clicks_follow_explorers_rules()
    {
        var s = New();
        s.Press(1, false, false); Assert.Equal("b", Of(s));
        s.Press(4, false, true); Assert.Equal("bcde", Of(s));
        s.Press(2, false, true); Assert.Equal("bc", Of(s)); // still from b
        s.Press(5, true, false); Assert.Equal("bcf", Of(s));
        s.Press(4, true, true); Assert.Equal("bcef", Of(s));
        s.Press(1, false, false); Assert.Equal("bcef", Of(s)); // may become a drag of all four
        s.Click(1); Assert.Equal("b", Of(s)); // it was a click
        s.Click(1); Assert.Equal("b", Of(s));
        s.Press(3, true, false); s.Click(3); Assert.Equal("bd", Of(s));
        s.Press(1, false, true); s.Click(1); Assert.Equal("bcd", Of(s));
    }

    /// <summary>Up to 0.2.0 it was deselected at once, and nothing was left to drag.</summary>
    [Fact]
    public void A_selected_item_can_be_dragged_with_ctrl()
    {
        var s = New(1, 2);
        s.Press(1, true, false);
        Assert.Equal("bc", Of(s));
        s.Click(1); // not dragged after all
        Assert.Equal("c", Of(s));
    }

    [Fact]
    public void Ctrl_moves_the_focus_alone()
    {
        var s = New(0);
        s.MoveTo(3, ctrl: true, shift: false);
        Assert.Equal(("a", 3), (Of(s), s.Focus));
        s.Toggle(3);
        Assert.Equal("ad", Of(s));
        s.MoveTo(5, ctrl: true, shift: true);
        Assert.Equal("adef", Of(s));
    }

    [Fact]
    public void The_selection_rectangle_swaps_with_ctrl()
    {
        var s = New(0, 1);
        s.BeginBand(keep: true);
        s.Band([1, 2]); Assert.Equal("ac", Of(s));
        s.Band([2]); Assert.Equal("abc", Of(s)); // b is outside again
        s.EndBand();
        s.BeginBand(keep: false);
        s.Band([3, 4]); Assert.Equal("de", Of(s));
        s.Band([]); Assert.Equal("", Of(s));
    }

    [Fact]
    public void Selection_and_focus_stay_on_their_items()
    {
        var s = New(1, 3);
        s.Show(["F", "D", "b", "a"]);
        Assert.Equal((2, 1), (s.Count, s.Focus));
        Assert.True(s.Contains("d") && s.Contains("B"));
        s.Show(["f", "b"]);
        Assert.Equal((1, 1), (s.Count, s.Focus)); // d is gone, its neighbour has the focus
        s.Show([]);
        Assert.Equal((0, -1), (s.Count, s.Focus));
    }

    /// <summary>Up to 0.2.0 each part was rounded down to nothing.</summary>
    [Fact]
    public void Small_wheel_movements_add_up()
    {
        var w = new WheelSteps();
        Assert.Equal([0, 0, -1, 0, 0, -1], new[] { -40, -40, -40, -40, -40, -40 }.Select(d => w.Add(d)));
        Assert.Equal([0, 0, 1], new[] { -80, 60, 60 }.Select(d => w.Add(d)));
        Assert.Equal(3, w.Add(360));
    }

    [Theory]
    [InlineData(96, 48, 300, 260, 0)]
    [InlineData(96, 48, 300, 260, 7)]
    [InlineData(144, 96, 1200, 900, 300)]
    [InlineData(120, 32, 118, 90, 5)]
    [InlineData(192, 256, 700, 500, 2)]
    public void Every_item_is_where_a_click_finds_it(uint dpi, int icon, int width, int height, int items)
    {
        var m = new FenceMetrics(dpi, icon, width, height, items);
        for (int i = 0; i < items; i++)
        {
            int scroll = m.ScrollTo(i, 0);
            Assert.InRange(scroll, 0, m.MaxScroll);
            var cell = m.Cell(i, scroll);
            var icons = m.IconIn(cell);
            Assert.Equal(icons, icons.Intersect(cell));
            Assert.Equal(m.LabelIn(cell), m.LabelIn(cell).Intersect(cell));
            Assert.InRange(i, m.Visible(scroll, height).From, m.Visible(scroll, height).To - 1);
            Assert.Equal([i], m.In(icons with { W = 1, H = 1 }, scroll));
            if (m.View.Contains(icons.CenterX, icons.CenterY) && icons.CenterY < height - m.Px(5))
                Assert.Equal(new FenceHit(FencePart.Item, Item: i), m.Hit(icons.CenterX, icons.CenterY, height, true, true, scroll));
        }
        Assert.Equal(items == 300, m.MaxScroll > 2000);
        Assert.Equal(m.MaxScroll == 0, m.Thumb(0, false).IsEmpty);
        if (m.MaxScroll == 0) return;
        // Dragging the thumb from one end to the other scrolls from one end to the other.
        var (top, bottom) = (m.Thumb(0, true), m.Thumb(m.MaxScroll, true));
        Assert.True(m.View.Contains(top.X, top.Y) && bottom.Bottom <= m.View.Bottom);
        Assert.Equal(m.MaxScroll, m.ScrollByThumb(0, bottom.Y - top.Y));
        Assert.Equal(FencePart.Scrollbar, m.Hit(top.CenterX - 1, top.CenterY, height, true, true, 0).Part);
    }

    [Fact]
    public void The_parts_of_a_fence()
    {
        var m = new FenceMetrics(96, 48, 400, 300, 3);
        FencePart Part(int x, int y, int shown = 300, bool open = true, bool buttons = true) => m.Hit(x, y, shown, open, buttons, 0, new RectI(100, 200, 80, 20)).Part;
        Assert.Equal(FencePart.Title, Part(100, 10));
        Assert.Equal(FencePart.MenuButton, Part(m.MenuButton.CenterX, m.MenuButton.CenterY));
        Assert.Equal(FencePart.RollButton, Part(m.RollButton.CenterX, m.RollButton.CenterY));
        Assert.Equal(FencePart.Title, Part(m.RollButton.CenterX, m.RollButton.CenterY, buttons: false));
        Assert.Equal(FencePart.Content, Part(200, 280));
        Assert.Equal(FencePart.Action, Part(110, 210));
        Assert.Equal(FencePart.None, Part(200, 200, shown: 32, open: false));
        Assert.Equal(new FenceHit(FencePart.Edge, Edge.Right | Edge.Bottom), m.Hit(399, 299, 300, true, true, 0));
        Assert.Equal(FencePart.Title, Part(200, 31, shown: 32, open: false)); // rolled up it can't be made higher
    }

    [Fact]
    public void Arrow_keys_stay_in_the_grid()
    {
        var g = new FenceGrid(80, 100, 330, 10); // rows of 4, 4 and 2
        Assert.Equal([0, 1, 5, 0], new[] { g.Navigate(-1, 1, 0), g.Navigate(0, 1, 0), g.Navigate(1, 0, 1), g.Navigate(0, -1, 0) });
        Assert.Equal(3, g.Navigate(3, 0, -1)); // not to the first one
        Assert.Equal(9, g.Navigate(7, 0, 1));  // the last row is shorter
        Assert.Equal(9, g.Navigate(9, 0, 1));
        Assert.Equal(2, g.Navigate(6, 0, -9)); // Page up
        Assert.Equal(8, g.Navigate(0, 0, 9));  // Page down
        Assert.Equal(-1, new FenceGrid(80, 100, 330, 0).Navigate(-1, 1, 0));
    }
}
