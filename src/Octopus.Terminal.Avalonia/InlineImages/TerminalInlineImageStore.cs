using System.IO.Compression;

namespace Octopus.Terminal.Avalonia.InlineImages;

/// <summary>Pixel/container format stored for a terminal inline image.</summary>
public enum TerminalInlineImageFormat
{
    Encoded, // PNG / JPEG / GIF / WebP / BMP decoded by Avalonia Bitmap
    Rgba32,
}

/// <summary>Dimension unit parsed from iTerm2 OSC 1337 width/height arguments.</summary>
public enum TerminalImageDimensionUnit
{
    Auto,
    Cells,
    Pixels,
    Percent,
}

public readonly record struct TerminalImageDimension(TerminalImageDimensionUnit Unit, double Value)
{
    public static TerminalImageDimension Auto => new(TerminalImageDimensionUnit.Auto, 0);
}

/// <summary>Immutable decoded image payload retained inside the LRU store (UI thread creates Bitmaps lazily).</summary>
public sealed class TerminalInlineImageData
{
    public required uint ImageId { get; init; }
    public required TerminalInlineImageFormat Format { get; init; }
    public required byte[] Bytes { get; init; }
    public required int PixelWidth { get; init; }
    public required int PixelHeight { get; init; }
    public required long EstimatedMemoryBytes { get; init; }
    public long LastAccessTick { get; set; }
}

/// <summary>One visible placement of an image anchored to an absolute scrollback row and column.</summary>
public sealed record TerminalInlineImagePlacement(
    long PlacementKey,
    uint ImageId,
    uint PlacementId,
    long AnchorRow,
    int AnchorCol,
    int Cols,
    int Rows,
    int ZIndex,
    bool PreserveAspectRatio,
    TerminalImageDimension WidthSpec,
    TerminalImageDimension HeightSpec);

/// <summary>
/// Thread-safe, memory-bounded LRU store for Kitty Graphics and iTerm2 (OSC 1337) terminal inline images.
/// </summary>
public sealed class TerminalInlineImageStore
{
    public const long DefaultMaxMemoryBytes = 32L * 1024 * 1024;
    public const long DefaultMaxSingleImageBytes = 8L * 1024 * 1024;
    public const int DefaultMaxImages = 64;
    public const int DefaultMaxPlacements = 256;

    private readonly object _gate = new();
    private readonly Dictionary<uint, TerminalInlineImageData> _images = [];
    private readonly List<TerminalInlineImagePlacement> _placements = [];
    private long _totalBytes;
    private long _accessClock;
    private long _nextPlacementKey;
    private uint _nextSyntheticImageId = 0x8000_0000u;
    private long _version;

    private long _maxMemoryBytes = DefaultMaxMemoryBytes;
    private long _maxSingleImageBytes = DefaultMaxSingleImageBytes;

    public long Version => Volatile.Read(ref _version);

    public long MaxMemoryBytes
    {
        get { lock (_gate) return _maxMemoryBytes; }
        set
        {
            var clamped = Math.Clamp(value, 1L * 1024 * 1024, 256L * 1024 * 1024);
            lock (_gate)
            {
                _maxMemoryBytes = clamped;
                EvictIfNeededLocked();
            }
        }
    }

    public long MaxSingleImageBytes
    {
        get { lock (_gate) return _maxSingleImageBytes; }
        set
        {
            var clamped = Math.Clamp(value, 256L * 1024, 64L * 1024 * 1024);
            lock (_gate) _maxSingleImageBytes = clamped;
        }
    }

    public int ImageCount { get { lock (_gate) return _images.Count; } }
    public int PlacementCount { get { lock (_gate) return _placements.Count; } }
    public long TotalMemoryBytes { get { lock (_gate) return _totalBytes; } }

    public event Action? Changed;

    public uint StoreKittyImage(
        uint requestedId,
        int formatCode,
        int pixelWidth,
        int pixelHeight,
        bool zlibCompressed,
        byte[] rawPayload)
    {
        if (rawPayload.Length == 0) return 0;

        byte[] payload;
        try
        {
            payload = zlibCompressed ? DecompressZlib(rawPayload, MaxSingleImageBytes) : rawPayload;
        }
        catch
        {
            return 0;
        }

        if (payload.Length == 0 || payload.Length > MaxSingleImageBytes) return 0;

        TerminalInlineImageFormat format;
        byte[] finalBytes;
        var width = pixelWidth;
        var height = pixelHeight;
        long estBytes;

        switch (formatCode)
        {
            case 100: // PNG
                if (!TryReadPngDimensions(payload, out var pngW, out var pngH))
                {
                    if (width <= 0 || height <= 0) return 0;
                }
                else
                {
                    width = pngW;
                    height = pngH;
                }
                format = TerminalInlineImageFormat.Encoded;
                finalBytes = payload;
                estBytes = Math.Max(payload.Length, (long)width * height * 4L);
                break;

            case 32: // RGBA32
                if (width <= 0 || height <= 0) return 0;
                if ((long)width * height * 4L > payload.Length) return 0;
                format = TerminalInlineImageFormat.Rgba32;
                finalBytes = payload;
                estBytes = (long)width * height * 4L;
                break;

            case 24: // RGB24 -> expand to RGBA32
                if (width <= 0 || height <= 0) return 0;
                var expectedRgb = (long)width * height * 3L;
                if (expectedRgb > payload.Length || (long)width * height * 4L > MaxSingleImageBytes) return 0;
                var rgba = new byte[width * height * 4];
                for (int src = 0, dst = 0; src < expectedRgb; src += 3, dst += 4)
                {
                    rgba[dst] = payload[src];
                    rgba[dst + 1] = payload[src + 1];
                    rgba[dst + 2] = payload[src + 2];
                    rgba[dst + 3] = 255;
                }
                format = TerminalInlineImageFormat.Rgba32;
                finalBytes = rgba;
                estBytes = rgba.Length;
                break;

            default:
                return 0;
        }

        if (estBytes > MaxSingleImageBytes) return 0;

        uint id;
        lock (_gate)
        {
            id = requestedId != 0 ? requestedId : _nextSyntheticImageId++;
            if (_images.Remove(id, out var previous))
            {
                _totalBytes = Math.Max(0, _totalBytes - previous.EstimatedMemoryBytes);
            }
            _images[id] = new TerminalInlineImageData
            {
                ImageId = id,
                Format = format,
                Bytes = finalBytes,
                PixelWidth = width,
                PixelHeight = height,
                EstimatedMemoryBytes = estBytes,
                LastAccessTick = ++_accessClock,
            };
            _totalBytes += estBytes;
            EvictIfNeededLocked();
            Interlocked.Increment(ref _version);
        }
        Changed?.Invoke();
        return id;
    }

    public uint StoreEncodedImage(byte[] encodedBytes)
    {
        if (encodedBytes.Length == 0 || encodedBytes.Length > MaxSingleImageBytes) return 0;
        TryReadImageDimensions(encodedBytes, out var w, out var h);
        var estBytes = w > 0 && h > 0
            ? Math.Max(encodedBytes.Length, (long)w * h * 4L)
            : encodedBytes.Length * 4L;
        if (estBytes > MaxSingleImageBytes) return 0;

        uint id;
        lock (_gate)
        {
            id = _nextSyntheticImageId++;
            _images[id] = new TerminalInlineImageData
            {
                ImageId = id,
                Format = TerminalInlineImageFormat.Encoded,
                Bytes = encodedBytes,
                PixelWidth = w,
                PixelHeight = h,
                EstimatedMemoryBytes = estBytes,
                LastAccessTick = ++_accessClock,
            };
            _totalBytes += estBytes;
            EvictIfNeededLocked();
            Interlocked.Increment(ref _version);
        }
        Changed?.Invoke();
        return id;
    }

    public void AddPlacement(
        uint imageId,
        uint placementId,
        long anchorRow,
        int anchorCol,
        int cols,
        int rows,
        int zIndex,
        bool preserveAspectRatio,
        TerminalImageDimension widthSpec,
        TerminalImageDimension heightSpec)
    {
        if (imageId == 0) return;
        lock (_gate)
        {
            if (!_images.TryGetValue(imageId, out var image)) return;
            image.LastAccessTick = ++_accessClock;

            if (placementId != 0)
            {
                _placements.RemoveAll(p => p.ImageId == imageId && p.PlacementId == placementId);
            }

            _placements.Add(new TerminalInlineImagePlacement(
                ++_nextPlacementKey,
                imageId,
                placementId,
                anchorRow,
                Math.Max(0, anchorCol),
                Math.Max(0, cols),
                Math.Max(0, rows),
                zIndex,
                preserveAspectRatio,
                widthSpec,
                heightSpec));

            while (_placements.Count > DefaultMaxPlacements)
            {
                _placements.RemoveAt(0);
            }
            Interlocked.Increment(ref _version);
        }
        Changed?.Invoke();
    }

    public void DeleteKitty(char deleteTarget, uint imageId, uint placementId, long cursorRow, int cursorCol)
    {
        var changed = false;
        var freeImages = char.IsUpper(deleteTarget);
        var target = char.ToLowerInvariant(deleteTarget);
        lock (_gate)
        {
            switch (target)
            {
                case 'a': // all visible placements
                    changed = _placements.Count > 0;
                    _placements.Clear();
                    if (freeImages && _images.Count > 0)
                    {
                        _images.Clear();
                        _totalBytes = 0;
                        changed = true;
                    }
                    break;
                case 'i': // by image id (and optional placement id)
                    if (imageId != 0)
                    {
                        var removed = placementId != 0
                            ? _placements.RemoveAll(p => p.ImageId == imageId && p.PlacementId == placementId)
                            : _placements.RemoveAll(p => p.ImageId == imageId);
                        changed |= removed > 0;
                        if (freeImages && !_placements.Any(p => p.ImageId == imageId) && _images.Remove(imageId, out var img))
                        {
                            _totalBytes = Math.Max(0, _totalBytes - img.EstimatedMemoryBytes);
                            changed = true;
                        }
                    }
                    break;
                case 'c': // placements intersecting cursor
                    var remC = _placements.RemoveAll(p =>
                        cursorRow >= p.AnchorRow && cursorRow < p.AnchorRow + Math.Max(1, p.Rows)
                        && cursorCol >= p.AnchorCol && cursorCol < p.AnchorCol + Math.Max(1, p.Cols));
                    changed |= remC > 0;
                    break;
            }
            if (changed) Interlocked.Increment(ref _version);
        }
        if (changed) Changed?.Invoke();
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (_images.Count == 0 && _placements.Count == 0) return;
            _images.Clear();
            _placements.Clear();
            _totalBytes = 0;
            Interlocked.Increment(ref _version);
        }
        Changed?.Invoke();
    }

    /// <summary>Captures a lightweight snapshot of placements for the requested layer (below vs above text).</summary>
    public IReadOnlyList<(TerminalInlineImagePlacement Placement, TerminalInlineImageData Image)> SnapshotForLayer(bool belowText)
    {
        lock (_gate)
        {
            if (_placements.Count == 0) return [];
            List<(TerminalInlineImagePlacement, TerminalInlineImageData)>? result = null;
            foreach (var p in _placements)
            {
                var isBelow = p.ZIndex < 0;
                if (isBelow != belowText) continue;
                if (_images.TryGetValue(p.ImageId, out var img))
                {
                    img.LastAccessTick = ++_accessClock;
                    (result ??= new List<(TerminalInlineImagePlacement, TerminalInlineImageData)>(_placements.Count)).Add((p, img));
                }
            }
            return result is null ? [] : result;
        }
    }

    private void EvictIfNeededLocked()
    {
        while ((_totalBytes > _maxMemoryBytes || _images.Count > DefaultMaxImages) && _images.Count > 1)
        {
            uint oldestId = 0;
            var oldestTick = long.MaxValue;
            foreach (var (id, img) in _images)
            {
                if (img.LastAccessTick < oldestTick)
                {
                    oldestTick = img.LastAccessTick;
                    oldestId = id;
                }
            }
            if (oldestId == 0 || !_images.Remove(oldestId, out var evicted)) break;
            _totalBytes = Math.Max(0, _totalBytes - evicted.EstimatedMemoryBytes);
            _placements.RemoveAll(p => p.ImageId == oldestId);
        }
    }

    private static byte[] DecompressZlib(byte[] compressed, long maxBytes)
    {
        using var input = new MemoryStream(compressed);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[16384];
        int read;
        while ((read = zlib.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (output.Length + read > maxBytes)
            {
                throw new InvalidOperationException("Decompressed image exceeds maximum size limit.");
            }
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    internal static bool TryReadPngDimensions(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (data.Length < 24) return false;
        // PNG signature: 89 50 4E 47 0D 0A 1A 0A, IHDR chunk at bytes 12..24
        if (data[0] != 0x89 || data[1] != 0x50 || data[2] != 0x4E || data[3] != 0x47) return false;
        width = (data[16] << 24) | (data[17] << 16) | (data[18] << 8) | data[19];
        height = (data[20] << 24) | (data[21] << 16) | (data[22] << 8) | data[23];
        return width > 0 && height > 0;
    }

    private static void TryReadImageDimensions(ReadOnlySpan<byte> data, out int width, out int height)
    {
        if (TryReadPngDimensions(data, out width, out height)) return;
        // GIF87a / GIF89a
        if (data.Length >= 10 && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F')
        {
            width = data[6] | (data[7] << 8);
            height = data[8] | (data[9] << 8);
            return;
        }
        width = 0;
        height = 0;
    }
}
