using OpenFences.Core;
using OpenFences.Model;
using OpenFences.Shell;

namespace OpenFences.Tests;

public class SnapperTests
{
    private static readonly RectI Work = new(0, 0, 1920, 1040);

    [Fact]
    public void Move_snaps_to_work_area_edge_with_gap()
    {
        var r = Snapper.SnapMove(new RectI(13, 300, 200, 100), [Work], [], threshold: 12, gap: 8);
        Assert.Equal(8, r.X);
        Assert.Equal(300, r.Y);
    }

    [Fact]
    public void Move_outside_threshold_is_untouched()
    {
        var input = new RectI(60, 300, 200, 100);
        Assert.Equal(input, Snapper.SnapMove(input, [Work], [], 12, 8));
    }

    [Fact]
    public void Move_docks_beside_neighbour_fence()
    {
        var other = new RectI(500, 100, 300, 200);
        // Left edge 5px away from neighbour's right edge + gap.
        var r = Snapper.SnapMove(new RectI(813, 120, 200, 150), [Work], [other], 12, 8);
        Assert.Equal(808, r.X);
    }

    [Fact]
    public void Neighbour_without_vertical_overlap_does_not_attract()
    {
        var other = new RectI(500, 800, 300, 100);
        var input = new RectI(813, 100, 200, 150);
        Assert.Equal(input.X, Snapper.SnapMove(input, [Work], [other], 12, 8).X);
    }

    [Fact]
    public void Resize_only_moves_dragged_edge()
    {
        var r = Snapper.SnapResize(new RectI(100, 100, 1805, 300), Edge.Right, [Work], [], 12, 8);
        Assert.Equal(100, r.X);
        Assert.Equal(1912, r.Right);
    }
}

public class IconSlotsTests
{
    private static readonly RectI Work = new(0, 0, 1920, 1040);

    [Fact]
    public void Slots_never_leave_the_work_area()
    {
        // 200 icons from a fence near the bottom-right corner: everything must stay visible.
        var slots = IconSlots.Layout(1800, 950, 200, cols: 3, spX: 76, spY: 100, Work);
        Assert.All(slots, s =>
        {
            Assert.InRange(s.X, Work.X, Work.Right - 76);
            Assert.InRange(s.Y, Work.Y, Work.Bottom - 100);
        });
    }

    [Fact]
    public void Occupied_slots_are_skipped_so_icons_never_overlap()
    {
        // An existing icon sits exactly where the 2nd slot would be (like LocalSend in the bug report).
        var occupied = new HashSet<(int, int)> { (76, 0) };
        var slots = IconSlots.Layout(0, 0, 3, cols: 3, spX: 76, spY: 100, Work, (x, y) => !occupied.Contains((x, y)));
        Assert.Equal([(0, 0), (152, 0), (0, 100)], slots); // skips the occupied cell, wraps within the 3 columns
        Assert.Equal(slots.Count, slots.Distinct().Count());
    }

    [Fact]
    public void Full_desktop_still_places_every_icon()
    {
        var slots = IconSlots.Layout(0, 0, 5, cols: 2, spX: 76, spY: 100, new RectI(0, 0, 200, 250), (_, _) => false);
        Assert.Equal(5, slots.Count); // nothing free: icons still get (clamped) positions, never lost
        Assert.All(slots, s => Assert.InRange(s.X, 0, 200 - 76));
    }

    [Fact]
    public void Overflow_continues_in_a_new_block_to_the_right()
    {
        var slots = IconSlots.Layout(0, 0, 25, cols: 2, spX: 76, spY: 100, Work); // 10 rows per block
        Assert.Equal((0, 0), slots[0]);
        Assert.Equal((76, 0), slots[1]);
        Assert.Equal((0, 900), slots[18]);
        Assert.Equal((152, 0), slots[20]); // block 2 starts right of block 1
    }
}

public class FenceGridTests
{
    [Fact]
    public void Columns_and_rows_follow_width()
    {
        var g = new FenceGrid(MinCellW: 80, CellH: 100, Width: 330, Count: 9);
        Assert.Equal(4, g.Columns);
        Assert.Equal(3, g.Rows);
        Assert.Equal(300, g.Height);
        // The columns share the whole width, and every pixel belongs to the cell that is drawn there.
        Assert.Equal((0, 330), (g.Cell(0).X, g.Cell(3).Right));
        for (int x = 0; x < 330; x++) Assert.True(g.Cell(g.HitTest(x, 0)).Contains(x, 0));
    }

    [Fact]
    public void Hit_test_maps_point_to_index()
    {
        var g = new FenceGrid(80, 100, 320, 6);
        Assert.Equal(0, g.HitTest(10, 10));
        Assert.Equal(5, g.HitTest(90, 150));
        Assert.Equal(-1, g.HitTest(250, 150)); // empty cell after last item
        Assert.Equal(-1, g.HitTest(-1, 10));
    }

    [Fact]
    public void Insertion_index_rounds_to_nearest_gap()
    {
        var g = new FenceGrid(80, 100, 320, 6);
        Assert.Equal(0, g.InsertionIndex(10, 50));
        Assert.Equal(1, g.InsertionIndex(70, 50));
        Assert.Equal(6, g.InsertionIndex(300, 150)); // clamped to Count
    }

}

public class PlacementTests
{
    private static MonitorDesc Mon(string dev, int w, int h, uint dpi = 96, bool primary = true) =>
        new(dev, new RectI(0, 0, w, h), new RectI(0, 0, w, h - 40), dpi, primary);

    [Fact]
    public void Same_topology_restores_exactly()
    {
        var m = Mon("D1", 1920, 1080);
        var saved = new RectI(100, 120, 300, 200);
        Assert.Equal(saved, Placement.Restore(saved, m.WorkArea, 96, m));
    }

    [Fact]
    public void Right_anchored_fence_stays_on_the_right_after_resolution_change()
    {
        var old = Mon("D1", 1920, 1080);
        var now = Mon("D1", 2560, 1440);
        var saved = new RectI(1920 - 310, 20, 300, 200); // 10px from right edge
        var r = Placement.Restore(saved, old.WorkArea, 96, now);
        Assert.Equal(2560 - 10, r.Right);
        Assert.Equal(20, r.Y);
    }

    [Fact]
    public void Dpi_change_scales_size()
    {
        var old = Mon("D1", 1920, 1080, 96);
        var now = Mon("D1", 1920, 1080, 144);
        var r = Placement.Restore(new RectI(10, 10, 200, 100), old.WorkArea, 96, now);
        Assert.Equal(300, r.W);
        Assert.Equal(150, r.H);
    }

    /// <summary>A fence of one pixel can neither be painted nor found.</summary>
    [Theory, InlineData(300, 1), InlineData(1, 200), InlineData(0, 0), InlineData(-5, 40)]
    public void A_damaged_size_is_replaced(int w, int h)
    {
        var m = new MonitorDesc("A", new RectI(0, 0, 1920, 1080), new RectI(0, 0, 1920, 1040), 96, true);
        var r = Placement.Restore(new RectI(10, 10, w, h), m.WorkArea, 96, m);
        Assert.Equal((300, 220), (r.W, r.H));
        r = Placement.Restore(new RectI(10, 10, 300, 200), m.WorkArea, 4_000_000_000, m); // a damaged scaling
        Assert.Equal((300, 220), (r.W, r.H));
    }

    [Fact]
    public void Missing_monitor_falls_back_to_primary_and_is_clamped()
    {
        var primary = Mon("P", 1920, 1080);
        var target = Placement.PickMonitor("GONE", new RectI(5000, 0, 300, 200), [primary]);
        Assert.Same(primary, target);
        var r = Placement.Restore(new RectI(5000, 0, 300, 200), new RectI(3840, 0, 1920, 1040), 96, target);
        Assert.True(r.Right <= primary.WorkArea.Right && r.X >= 0);
    }
}

public class WallpaperMathTests
{
    private static readonly RectF Target = new(0, 0, 1920, 1080);

    [Fact]
    public void Fill_covers_and_crops()
    {
        var r = WallpaperMath.Place(WallpaperPosition.Fill, 1000, 1000, Target);
        Assert.Equal(1920, r.W, 3);
        Assert.Equal(1920, r.H, 3);
        Assert.Equal(-420, r.Y, 3);
    }

    [Fact]
    public void Fit_letterboxes()
    {
        var r = WallpaperMath.Place(WallpaperPosition.Fit, 1000, 1000, Target);
        Assert.Equal(1080, r.W, 3);
        Assert.Equal(420, r.X, 3);
    }

    [Fact]
    public void Stretch_and_center()
    {
        Assert.Equal(Target, WallpaperMath.Place(WallpaperPosition.Stretch, 10, 10, Target));
        var c = WallpaperMath.Place(WallpaperPosition.Center, 100, 50, Target);
        Assert.Equal(new RectF(910, 515, 100, 50), c);
    }

    [Theory]
    [InlineData(1, 1, 3)]
    [InlineData(1, 40, 10)]
    [InlineData(37, 5, 10)]
    [InlineData(64, 48, 1)]
    [InlineData(50, 50, 90)]
    public void Box_blur_is_the_exact_average_of_the_window(int w, int h, int r)
    {
        var rng = new Random(w + h);
        var px = Enumerable.Range(0, w * h).Select(i => i % 7 == 0 ? 0xFFFFFFFF : (uint)rng.NextInt64(1L << 32)).ToArray();
        uint[] Average(uint[] from, int dx, int dy) => Enumerable.Range(0, w * h).Select(at =>
        {
            uint result = 0;
            for (int shift = 0; shift < 32; shift += 8)
            {
                long sum = 0;
                for (int i = -r; i <= r; i++) sum += from[Math.Clamp(at / w + i * dy, 0, h - 1) * w + Math.Clamp(at % w + i * dx, 0, w - 1)] >> shift & 255;
                result |= (uint)(sum / (2 * r + 1)) << shift;
            }
            return result;
        }).ToArray();
        var expected = Average(Average(px, 1, 0), 0, 1);
        BoxBlur.Blur(px, w, h, r, passes: 1);
        Assert.Equal(expected, px);
    }

    [Fact]
    public void Box_blur_preserves_flat_colour_and_spreads_a_spike()
    {
        var flat = Enumerable.Repeat(0xFF336699u, 64).ToArray();
        BoxBlur.Blur(flat, 8, 8, 2);
        Assert.All(flat, p => Assert.Equal(0xFF336699u, p));

        var spike = new uint[9 * 9];
        spike[4 * 9 + 4] = 0xFFFFFFFF;
        BoxBlur.Blur(spike, 9, 9, 1, passes: 1);
        Assert.NotEqual(0u, spike[4 * 9 + 3]);
        Assert.True((spike[4 * 9 + 4] >> 24) < 255);
    }
}

public class PersistenceTests
{
    [Fact]
    public void Layout_round_trips_and_writes_atomically()
    {
        string dir = Path.Combine(Path.GetTempPath(), "openfences-tests-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "layout.json");
        try
        {
            var store = new LayoutStore(path);
            var doc = new LayoutDocument { OriginalFolderFlags = 5, HoverPeek = false };
            doc.Fences.Add(new FenceModel { Title = "Apps", Bounds = new RectI(1, 2, 3, 4), Items = ["C:\\a.lnk", "::{645FF040-5081-101B-9F08-00AA002F954E}"], RolledUp = true });
            store.Save(doc);

            Assert.False(File.Exists(path + ".tmp"));
            var back = store.Load();
            Assert.Equal(5u, back.OriginalFolderFlags);
            Assert.False(back.HoverPeek);
            var f = Assert.Single(back.Fences);
            Assert.Equal("Apps", f.Title);
            Assert.Equal(new RectI(1, 2, 3, 4), f.Bounds);
            Assert.True(f.RolledUp);
            Assert.Equal(2, f.Items.Count);
            Assert.DoesNotContain("\"right\"", File.ReadAllText(path)); // computed members aren't persisted
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Corrupt_layout_is_preserved_and_replaced_with_empty()
    {
        string dir = Path.Combine(Path.GetTempPath(), "openfences-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "layout.json");
        try
        {
            File.WriteAllText(path, "{ not json");
            var doc = new LayoutStore(path).Load();
            Assert.Empty(doc.Fences);
            Assert.True(File.Exists(path + ".corrupt"));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}

public class IconTests
{
    [Fact]
    public void Fully_transparent_bitmaps_are_treated_as_opaque()
    {
        var px = new byte[] { 10, 20, 30, 0, 40, 50, 60, 0 };
        IconLoader.FixAlpha(px);
        Assert.Equal(255, px[3]);
        Assert.Equal(255, px[7]);

        var withAlpha = new byte[] { 10, 20, 30, 128, 0, 0, 0, 0 };
        IconLoader.FixAlpha(withAlpha);
        Assert.Equal(128, withAlpha[3]);
        Assert.Equal(0, withAlpha[7]);
    }

    [Fact]
    public void Straight_alpha_is_premultiplied()
    {
        // White at 50 % alpha in straight form: colour 255 > alpha 128 → must become ~128.
        var px = new byte[] { 255, 255, 255, 128, 0, 0, 255, 255 };
        IconLoader.FixAlpha(px);
        Assert.Equal(new byte[] { 128, 128, 128, 128, 0, 0, 255, 255 }, px);
    }

    [Fact]
    public void Already_premultiplied_data_is_untouched()
    {
        var px = new byte[] { 60, 60, 60, 128, 10, 20, 30, 40 };
        var copy = (byte[])px.Clone();
        IconLoader.FixAlpha(px);
        Assert.Equal(copy, px);
    }
}
