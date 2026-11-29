using System.IO.Compression;
using System.Text;
using Octopus.Terminal.Avalonia.InlineImages;
using Xunit;

namespace Octopus.Terminal.Tests;

/// <summary>Regression tests for Issue #69 (Kitty graphics & iTerm2 OSC 1337 inline terminal images, chunking, zlib, delete, LRU cap).</summary>
public sealed class TerminalInlineImageTests
{
    // Valid 1x1 red PNG
    private static readonly byte[] OneByOnePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [Fact]
    public void Issue69_KittyGraphics_SupportsQueryPngDirectChunkedZlibAndDelete()
    {
        var store = new TerminalInlineImageStore();
        var replies = new List<string>();
        var cursor = (Row: 5L, Col: 2);
        var parser = new TerminalInlineImageParser(
            store,
            () => cursor,
            bytes => replies.Add(Encoding.ASCII.GetString(bytes)));

        // 1) Capability query responds OK.
        parser.Feed("\x1b_Gi=31,s=1,v=1,a=q,t=d,f=24;AAAA\x1b\\"u8);
        Assert.Contains("\x1b_Gi=31;OK\x1b\\", replies);
        Assert.Equal(0, store.ImageCount);

        // 2) Direct PNG transmit+display (a=T, f=100) split across arbitrary byte chunks.
        var b64 = Convert.ToBase64String(OneByOnePng);
        var half = b64.Length / 2;
        var seq1 = Encoding.ASCII.GetBytes($"\x1b_Ga=T,f=100,i=42,c=10,r=4,z=-1,m=1;{b64[..half]}\x1b\\");
        var seq2 = Encoding.ASCII.GetBytes($"\x1b_Gm=0;{b64[half..]}\x1b\\");
        parser.Feed(seq1.AsSpan(0, 12));
        parser.Feed(seq1.AsSpan(12));
        Assert.Equal(0, store.PlacementCount);
        parser.Feed(seq2);

        Assert.Equal(1, store.ImageCount);
        Assert.Equal(1, store.PlacementCount);
        var below = store.SnapshotForLayer(belowText: true);
        var item = Assert.Single(below);
        Assert.Equal(42u, item.Placement.ImageId);
        Assert.Equal(5L, item.Placement.AnchorRow);
        Assert.Equal(2, item.Placement.AnchorCol);
        Assert.Equal(10, item.Placement.Cols);
        Assert.Equal(4, item.Placement.Rows);
        Assert.Equal(1, item.Image.PixelWidth);
        Assert.Equal(1, item.Image.PixelHeight);

        // 3) Zlib-compressed RGBA32 image (f=32, o=z).
        byte[] rgba = [255, 0, 0, 255, 0, 255, 0, 255];
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(rgba, 0, rgba.Length);
        }
        var zSeq = Encoding.ASCII.GetBytes($"\x1b_Ga=T,f=32,o=z,s=2,v=1,i=43;{Convert.ToBase64String(ms.ToArray())}\x1b\\");
        parser.Feed(zSeq);
        Assert.Equal(2, store.ImageCount);
        Assert.Single(store.SnapshotForLayer(belowText: false));

        // 4) Delete by image id (a=d, d=I frees image + placement).
        parser.Feed("\x1b_Ga=d,d=I,i=42\x1b\\"u8);
        Assert.Equal(1, store.ImageCount);
        Assert.Empty(store.SnapshotForLayer(belowText: true));
    }

    [Fact]
    public void Issue69_ITerm2Osc1337_ParsesInlineImageWithDimensionsAndBelOrStTerminator()
    {
        var store = new TerminalInlineImageStore();
        var parser = new TerminalInlineImageParser(store, () => (12L, 0));

        var b64 = Convert.ToBase64String(OneByOnePng);
        var osc = Encoding.ASCII.GetBytes($"\x1b]1337;File=inline=1;width=20;height=10px;preserveAspectRatio=1:{b64}\x07");
        parser.Feed(osc);

        Assert.Equal(1, store.ImageCount);
        var placed = Assert.Single(store.SnapshotForLayer(belowText: false));
        Assert.Equal(12L, placed.Placement.AnchorRow);
        Assert.Equal(20, placed.Placement.Cols);
        Assert.Equal(TerminalImageDimensionUnit.Pixels, placed.Placement.HeightSpec.Unit);
        Assert.Equal(10, placed.Placement.HeightSpec.Value);
        Assert.True(placed.Placement.PreserveAspectRatio);
    }

    [Fact]
    public void Issue69_Store_EnforcesSingleImageLimitAndLruMemoryEviction()
    {
        var store = new TerminalInlineImageStore
        {
            MaxMemoryBytes = 1L * 1024 * 1024,      // 1 MB total
            MaxSingleImageBytes = 512L * 1024,      // 512 KB per image
        };

        // Oversized single image (> 512 KB) is rejected safely.
        var tooBig = new byte[600 * 1024];
        Assert.Equal(0u, store.StoreKittyImage(1, 32, 400, 400, false, tooBig));
        Assert.Equal(0, store.ImageCount);

        // Three 400 KB images exceed 1 MB budget -> oldest is evicted via LRU.
        var imgBytes = new byte[400 * 1024]; // 256x400 RGBA = 409,600 bytes
        var id1 = store.StoreKittyImage(10, 32, 256, 400, false, imgBytes);
        var id2 = store.StoreKittyImage(11, 32, 256, 400, false, imgBytes);
        Assert.Equal(2, store.ImageCount);
        Assert.True(store.TotalMemoryBytes <= store.MaxMemoryBytes);

        var id3 = store.StoreKittyImage(12, 32, 256, 400, false, imgBytes);
        Assert.NotEqual(0u, id1);
        Assert.NotEqual(0u, id2);
        Assert.NotEqual(0u, id3);
        Assert.Equal(2, store.ImageCount);
        Assert.True(store.TotalMemoryBytes <= store.MaxMemoryBytes);
    }
}
