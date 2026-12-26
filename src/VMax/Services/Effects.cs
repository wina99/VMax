using System.IO;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;

namespace VMax.Services;

// ---------------------------------------------------------------------------
// Frame effects for VMax: .cube 3D LUTs, built-in colour looks, procedurally
// generated virtual-set backgrounds, chroma-key compositing, and the
// per-input pipeline that ties them together.
//
// All frames are tightly packed BGRA byte arrays (4 bytes per pixel, alpha
// last) of the supplied width/height (1280x720 or 1920x1080 in practice).
// Hot paths run Parallel.For over rows and allocate nothing per frame beyond
// cache misses (and Parallel.For's own small internal bookkeeping).
// ---------------------------------------------------------------------------

/// <summary>Shared validation / clamping helpers for the effect classes.</summary>
internal static class EffectGuard
{
    public static void ValidateFrame(byte[] frame, int width, int height, string paramName)
    {
        ArgumentNullException.ThrowIfNull(frame, paramName);
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be positive.");
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be positive.");
        if ((long)frame.Length < (long)width * height * 4)
            throw new ArgumentException(
                $"Frame buffer is too small for {width}x{height} BGRA " +
                $"(need {(long)width * height * 4} bytes, got {frame.Length}).", paramName);
    }

    public static float Clamp01(float value) =>
        float.IsNaN(value) ? 0f : Math.Clamp(value, 0f, 1f);

    public static double Clamp01(double value) =>
        double.IsNaN(value) ? 0d : Math.Clamp(value, 0d, 1d);

    /// <summary>Round a 0..255 float to a byte, clamping out-of-range values.</summary>
    public static byte ToByte(float value) =>
        value <= 0f ? (byte)0 : value >= 255f ? (byte)255 : (byte)(value + 0.5f);
}

/// <summary>
/// A 3D colour lookup table loaded from an Adobe/Iridas <c>.cube</c> file.
/// Data is stored red-fastest exactly as in the file; sampling uses trilinear
/// interpolation. Instances are immutable and safe to apply from several
/// threads at once (each call writes only into its own frame buffer).
/// </summary>
public sealed class CubeLut
{
    private readonly float[] _data;          // Size^3 RGB triplets, red fastest
    private readonly float[] _domainMin;     // R, G, B
    private readonly float[] _domainScale;   // (Size-1) / (domainMax - domainMin), R, G, B

    private CubeLut(int size, float[] data, float[] domainMin, float[] domainMax)
    {
        Size = size;
        _data = data;
        _domainMin = domainMin;
        _domainScale = new float[3];
        for (int i = 0; i < 3; i++)
            _domainScale[i] = (size - 1) / (domainMax[i] - domainMin[i]);
    }

    /// <summary>Edge length of the cube (e.g. 33 for a 33x33x33 LUT).</summary>
    public int Size { get; }

    /// <summary>
    /// Parse a <c>.cube</c> file: <c>LUT_3D_SIZE</c>, optional
    /// <c>DOMAIN_MIN</c>/<c>DOMAIN_MAX</c> (or <c>LUT_3D_INPUT_RANGE</c>),
    /// then <c>Size^3</c> lines of "r g b" floats, red varying fastest.
    /// Comments (<c>#</c>) and <c>TITLE</c> are ignored.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// The file is missing, unreadable, not a 3D .cube LUT, or its data does
    /// not match the declared size. The message says what was wrong.
    /// </exception>
    public static CubeLut Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        string[] lines;
        try
        {
            lines = File.ReadAllLines(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"Could not read LUT file '{path}': {ex.Message}", ex);
        }

        int size = 0;
        float[] domainMin = { 0f, 0f, 0f };
        float[] domainMax = { 1f, 1f, 1f };
        var data = new List<float>();

        for (int lineNo = 0; lineNo < lines.Length; lineNo++)
        {
            string line = lines[lineNo].Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;

            // Strip trailing comments (TITLE lines are skipped before this
            // matters, so a '#' inside a title is harmless).
            int hash = line.IndexOf('#');
            if (hash > 0)
                line = line[..hash].TrimEnd();
            if (line.Length == 0)
                continue;

            string[] tokens = line.Split(
                new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            string keyword = tokens[0].ToUpperInvariant();

            switch (keyword)
            {
                case "TITLE":
                    continue;
                case "LUT_3D_SIZE":
                    if (tokens.Length != 2 ||
                        !int.TryParse(tokens[1], NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out size))
                        throw Bad(path, lineNo, "LUT_3D_SIZE must be followed by one integer.");
                    if (size is < 2 or > 256)
                        throw Bad(path, lineNo, $"LUT_3D_SIZE {size} is out of range (2..256).");
                    if (data.Capacity == 0)
                    {
                        long capacity = (long)size * size * size * 3;
                        if (capacity <= int.MaxValue)
                            data.Capacity = (int)capacity;
                    }
                    continue;
                case "LUT_1D_SIZE":
                case "LUT_1D_INPUT_RANGE":
                    throw Bad(path, lineNo,
                        "1D (or combined 1D+3D) .cube LUTs are not supported; use a pure 3D LUT.");
                case "DOMAIN_MIN":
                    domainMin = ParseTriplet(path, lineNo, tokens, "DOMAIN_MIN");
                    continue;
                case "DOMAIN_MAX":
                    domainMax = ParseTriplet(path, lineNo, tokens, "DOMAIN_MAX");
                    continue;
                case "LUT_3D_INPUT_RANGE":
                    if (tokens.Length != 3 ||
                        !TryFloat(tokens[1], out float rangeMin) ||
                        !TryFloat(tokens[2], out float rangeMax))
                        throw Bad(path, lineNo, "LUT_3D_INPUT_RANGE must be followed by two numbers.");
                    domainMin = new[] { rangeMin, rangeMin, rangeMin };
                    domainMax = new[] { rangeMax, rangeMax, rangeMax };
                    continue;
            }

            if (char.IsLetter(tokens[0][0]) || tokens[0][0] == '_')
                continue; // unknown keyword line: ignore for forward compatibility

            if (tokens.Length != 3 ||
                !TryFloat(tokens[0], out float r) ||
                !TryFloat(tokens[1], out float g) ||
                !TryFloat(tokens[2], out float b))
                throw Bad(path, lineNo, $"expected a data line 'r g b' but found '{line}'.");

            data.Add(r);
            data.Add(g);
            data.Add(b);
        }

        if (size == 0)
            throw new InvalidDataException(
                $"LUT file '{path}' has no LUT_3D_SIZE entry; it is not a 3D .cube LUT.");

        long expected = (long)size * size * size * 3;
        if (data.Count != expected)
            throw new InvalidDataException(
                $"LUT file '{path}' declares LUT_3D_SIZE {size} " +
                $"({expected / 3} entries) but contains {data.Count / 3} data entries.");

        for (int i = 0; i < 3; i++)
        {
            if (!(domainMax[i] > domainMin[i]))
                throw new InvalidDataException(
                    $"LUT file '{path}' has an invalid domain: DOMAIN_MAX must exceed DOMAIN_MIN.");
        }

        return new CubeLut(size, data.ToArray(), domainMin, domainMax);
    }

    /// <summary>
    /// Apply the LUT in place to a BGRA frame, blending by
    /// <paramref name="intensity"/> (0 = unchanged, 1 = full LUT).
    /// Alpha is left untouched.
    /// </summary>
    public void Apply(byte[] bgra, int width, int height, float intensity)
    {
        EffectGuard.ValidateFrame(bgra, width, height, nameof(bgra));
        intensity = EffectGuard.Clamp01(intensity);
        if (intensity <= 0f)
            return;

        float[] data = _data;
        int size = Size;
        int rowStride = size * 3;          // one step in G
        int sliceStride = size * size * 3; // one step in B
        float maxCoord = size - 1;
        float minR = _domainMin[0], minG = _domainMin[1], minB = _domainMin[2];
        float scaleR = _domainScale[0], scaleG = _domainScale[1], scaleB = _domainScale[2];
        const float inv255 = 1f / 255f;

        Parallel.For(0, height, y =>
        {
            int i = y * width * 4;
            int rowEnd = i + width * 4;
            for (; i < rowEnd; i += 4)
            {
                float b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];

                float fr = Math.Clamp((r * inv255 - minR) * scaleR, 0f, maxCoord);
                float fg = Math.Clamp((g * inv255 - minG) * scaleG, 0f, maxCoord);
                float fb = Math.Clamp((b * inv255 - minB) * scaleB, 0f, maxCoord);

                int r0 = (int)fr, g0 = (int)fg, b0 = (int)fb;
                float tr = fr - r0, tg = fg - g0, tb = fb - b0;
                // Zero the step on the top face so corner fetches stay in
                // bounds (their weight is zero there anyway).
                int dr = r0 < size - 1 ? 3 : 0;
                int dg = g0 < size - 1 ? rowStride : 0;
                int db = b0 < size - 1 ? sliceStride : 0;
                int baseIndex = (b0 * size + g0) * size * 3 + r0 * 3;

                float lutR = Trilinear(data, baseIndex, dr, dg, db, tr, tg, tb, 0) * 255f;
                float lutG = Trilinear(data, baseIndex, dr, dg, db, tr, tg, tb, 1) * 255f;
                float lutB = Trilinear(data, baseIndex, dr, dg, db, tr, tg, tb, 2) * 255f;

                bgra[i] = EffectGuard.ToByte(b + (lutB - b) * intensity);
                bgra[i + 1] = EffectGuard.ToByte(g + (lutG - g) * intensity);
                bgra[i + 2] = EffectGuard.ToByte(r + (lutR - r) * intensity);
            }
        });
    }

    private static float Trilinear(float[] data, int baseIndex, int dr, int dg, int db,
        float tr, float tg, float tb, int channel)
    {
        int i = baseIndex + channel;
        float c000 = data[i], c100 = data[i + dr];
        float c010 = data[i + dg], c110 = data[i + dg + dr];
        float c001 = data[i + db], c101 = data[i + db + dr];
        float c011 = data[i + db + dg], c111 = data[i + db + dg + dr];

        float c00 = c000 + (c100 - c000) * tr;
        float c10 = c010 + (c110 - c010) * tr;
        float c01 = c001 + (c101 - c001) * tr;
        float c11 = c011 + (c111 - c011) * tr;
        float c0 = c00 + (c10 - c00) * tg;
        float c1 = c01 + (c11 - c01) * tg;
        return c0 + (c1 - c0) * tb;
    }

    private static bool TryFloat(string token, out float value) =>
        float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
        && float.IsFinite(value);

    private static float[] ParseTriplet(string path, int lineNo, string[] tokens, string keyword)
    {
        if (tokens.Length != 4 ||
            !TryFloat(tokens[1], out float x) ||
            !TryFloat(tokens[2], out float y) ||
            !TryFloat(tokens[3], out float z))
            throw Bad(path, lineNo, $"{keyword} must be followed by three numbers.");
        return new[] { x, y, z };
    }

    private static InvalidDataException Bad(string path, int lineNo, string message) =>
        new($"Invalid LUT file '{path}' (line {lineNo + 1}): {message}");
}

/// <summary>
/// Built-in colour grades ("looks") applied per pixel: channel gains and
/// offsets, saturation/vibrance, an S-curve for contrast, and split toning
/// (separate shadow/highlight tints). Stateless and thread-safe.
/// </summary>
public static class ColorLooks
{
    /// <summary>Look names for UI pickers, in display order. Index 0 is off.</summary>
    public static string[] Names { get; } =
        { "None", "Warm", "Cool", "Cinematic", "B&W", "Vivid" };

    /// <summary>
    /// Apply a named look in place to a BGRA frame, blending by
    /// <paramref name="intensity"/> (0..1). "None", an unknown name, or
    /// intensity 0 is a no-op. Alpha is left untouched.
    /// </summary>
    public static void Apply(byte[] bgra, int width, int height, string look, float intensity)
    {
        EffectGuard.ValidateFrame(bgra, width, height, nameof(bgra));
        intensity = EffectGuard.Clamp01(intensity);
        if (intensity <= 0f || string.IsNullOrWhiteSpace(look))
            return;
        if (!TryGetParams(look.Trim(), out LookParams p))
            return;

        const float inv255 = 1f / 255f;
        Parallel.For(0, height, y =>
        {
            int i = y * width * 4;
            int rowEnd = i + width * 4;
            for (; i < rowEnd; i += 4)
            {
                float b0 = bgra[i], g0 = bgra[i + 1], r0 = bgra[i + 2];

                // Channel gains + offsets (white-balance / tint shift).
                float r = r0 * inv255 * p.GainR + p.OffsetR;
                float g = g0 * inv255 * p.GainG + p.OffsetG;
                float b = b0 * inv255 * p.GainB + p.OffsetB;

                // Saturation (plus vibrance: boost muted colours more).
                float luma = Math.Clamp(0.2126f * r + 0.7152f * g + 0.0722f * b, 0f, 1f);
                float sat = p.Saturation;
                if (p.Vibrance > 0f)
                {
                    float spread = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
                    sat += p.Vibrance * (1f - Math.Clamp(spread, 0f, 1f));
                }
                r = luma + (r - luma) * sat;
                g = luma + (g - luma) * sat;
                b = luma + (b - luma) * sat;

                // S-curve contrast (smoothstep mix), then split toning.
                r = SCurve(r, p.Contrast);
                g = SCurve(g, p.Contrast);
                b = SCurve(b, p.Contrast);

                float shadowW = (1f - luma) * (1f - luma);
                float highW = luma * luma;
                r += p.ShadowR * shadowW + p.HighR * highW;
                g += p.ShadowG * shadowW + p.HighG * highW;
                b += p.ShadowB * shadowW + p.HighB * highW;

                bgra[i] = EffectGuard.ToByte(b0 + (Math.Clamp(b, 0f, 1f) * 255f - b0) * intensity);
                bgra[i + 1] = EffectGuard.ToByte(g0 + (Math.Clamp(g, 0f, 1f) * 255f - g0) * intensity);
                bgra[i + 2] = EffectGuard.ToByte(r0 + (Math.Clamp(r, 0f, 1f) * 255f - r0) * intensity);
            }
        });
    }

    private static float SCurve(float c, float amount)
    {
        c = Math.Clamp(c, 0f, 1f);
        float s = c * c * (3f - 2f * c);
        return c + (s - c) * amount;
    }

    private static bool TryGetParams(string look, out LookParams p)
    {
        // Gains/offsets/tints are in R,G,B order.
        switch (look.ToUpperInvariant())
        {
            case "WARM": // golden-hour: red gain up, blue down, warm shadows
                p = new LookParams(
                    gainR: 1.12f, gainG: 1.02f, gainB: 0.84f,
                    offsetR: 0.030f, offsetG: 0.012f, offsetB: -0.010f,
                    saturation: 1.06f, vibrance: 0f, contrast: 0.12f,
                    shadowR: 0.020f, shadowG: 0.006f, shadowB: -0.012f,
                    highR: 0.025f, highG: 0.010f, highB: -0.020f);
                return true;
            case "COOL": // steel-blue: blue gain up, red down, icy shadows
                p = new LookParams(
                    gainR: 0.88f, gainG: 1.00f, gainB: 1.14f,
                    offsetR: -0.010f, offsetG: 0.004f, offsetB: 0.022f,
                    saturation: 1.02f, vibrance: 0f, contrast: 0.14f,
                    shadowR: -0.012f, shadowG: 0.004f, shadowB: 0.028f,
                    highR: -0.018f, highG: 0.002f, highB: 0.022f);
                return true;
            case "CINEMATIC": // teal shadows, orange highlights, muted, contrasty
                p = new LookParams(
                    gainR: 1.04f, gainG: 1.00f, gainB: 0.96f,
                    offsetR: -0.012f, offsetG: -0.004f, offsetB: 0.008f,
                    saturation: 0.82f, vibrance: 0f, contrast: 0.38f,
                    shadowR: -0.020f, shadowG: 0.018f, shadowB: 0.030f,
                    highR: 0.035f, highG: 0.014f, highB: -0.025f);
                return true;
            case "B&W": // Rec.709 luma with a gentle contrast curve
                p = new LookParams(
                    gainR: 1f, gainG: 1f, gainB: 1f,
                    offsetR: 0f, offsetG: 0f, offsetB: 0f,
                    saturation: 0f, vibrance: 0f, contrast: 0.32f,
                    shadowR: 0f, shadowG: 0f, shadowB: 0f,
                    highR: 0f, highG: 0f, highB: 0f);
                return true;
            case "VIVID": // punchy saturation + vibrance, mild contrast
                p = new LookParams(
                    gainR: 1.03f, gainG: 1.02f, gainB: 1.03f,
                    offsetR: 0f, offsetG: 0f, offsetB: 0f,
                    saturation: 1.38f, vibrance: 0.35f, contrast: 0.22f,
                    shadowR: 0.004f, shadowG: 0f, shadowB: 0.008f,
                    highR: 0.008f, highG: 0.004f, highB: 0f);
                return true;
            default: // "None" and anything unknown
                p = default;
                return false;
        }
    }

    private readonly struct LookParams
    {
        public LookParams(
            float gainR, float gainG, float gainB,
            float offsetR, float offsetG, float offsetB,
            float saturation, float vibrance, float contrast,
            float shadowR, float shadowG, float shadowB,
            float highR, float highG, float highB)
        {
            GainR = gainR; GainG = gainG; GainB = gainB;
            OffsetR = offsetR; OffsetG = offsetG; OffsetB = offsetB;
            Saturation = saturation; Vibrance = vibrance; Contrast = contrast;
            ShadowR = shadowR; ShadowG = shadowG; ShadowB = shadowB;
            HighR = highR; HighG = highG; HighB = highB;
        }

        public float GainR { get; }
        public float GainG { get; }
        public float GainB { get; }
        public float OffsetR { get; }
        public float OffsetG { get; }
        public float OffsetB { get; }
        public float Saturation { get; }
        public float Vibrance { get; }
        public float Contrast { get; }
        public float ShadowR { get; }
        public float ShadowG { get; }
        public float ShadowB { get; }
        public float HighR { get; }
        public float HighG { get; }
        public float HighB { get; }
    }
}

/// <summary>
/// Broadcast virtual-set backgrounds for chroma keying: twelve built-in sets
/// rendered procedurally with GDI+ (perspective studio: back wall with glowing
/// screens and light panels, reflective floor, anchor desk) plus custom image
/// backgrounds. Results are cached and shared — callers must not mutate the
/// returned arrays. Thread-safe.
/// </summary>
public static class VirtualSets
{
    /// <summary>Built-in set names for UI pickers, in display order (12).</summary>
    public static string[] Names { get; } =
    {
        "News Studio Blue",
        "Breaking News Red",
        "Morning Show Sunrise",
        "Sports Center Green",
        "Finance Desk Gold",
        "Weather Center Sky",
        "Talk Show Lounge",
        "Esports Arena Neon",
        "Capitol Forum",
        "Lifestyle Warm",
        "Music Stage Magenta",
        "Corporate Minimal",
    };

    private static readonly object CacheLock = new();
    private static readonly Dictionary<(int Index, int Width, int Height), byte[]> BuiltInCache = new();
    private static readonly Dictionary<(string Path, long WriteTicks, int Width, int Height), byte[]> CustomCache = new();
    private static readonly Dictionary<(string Path, long WriteTicks, int Width, int Height), string> CustomFailures = new();

    /// <summary>
    /// Get a built-in virtual set as an opaque BGRA frame of the requested
    /// size. Rendered once per index+size and cached; the same array is
    /// returned on every call, so do not modify it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Index outside 0..11.</exception>
    public static byte[] GetBackground(int index, int width, int height)
    {
        if ((uint)index >= (uint)Names.Length)
            throw new ArgumentOutOfRangeException(nameof(index), index,
                $"Virtual set index must be 0..{Names.Length - 1}.");
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be positive.");
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be positive.");

        lock (CacheLock)
        {
            var key = (index, width, height);
            if (BuiltInCache.TryGetValue(key, out byte[]? cached))
                return cached;
            if (BuiltInCache.Count >= 48)
                BuiltInCache.Clear(); // bound memory if many sizes are requested
            byte[] rendered = RenderSet(index, width, height);
            BuiltInCache[key] = rendered;
            return rendered;
        }
    }

    /// <summary>
    /// Load an image file as a background: cover-cropped (scaled to fill,
    /// centre-cropped) to the requested size, opaque BGRA. Cached by
    /// path + last-write time + size, so editing the file picks up the new
    /// version. Failures are cached under the same key and rethrown without
    /// touching the disk again until the file changes.
    /// </summary>
    /// <exception cref="InvalidDataException">The file is missing or not a readable image.</exception>
    public static byte[] LoadCustomBackground(string path, int width, int height)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be positive.");
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be positive.");

        long writeTicks = LastWriteTicks(path);
        var key = (path, writeTicks, width, height);

        lock (CacheLock)
        {
            if (CustomCache.TryGetValue(key, out byte[]? cached))
                return cached;
            if (CustomFailures.TryGetValue(key, out string? failure))
                throw new InvalidDataException(failure);
            if (CustomCache.Count + CustomFailures.Count >= 32)
            {
                CustomCache.Clear();
                CustomFailures.Clear();
            }

            try
            {
                byte[] loaded = LoadAndCoverCrop(path, width, height);
                CustomCache[key] = loaded;
                return loaded;
            }
            catch (Exception ex)
            {
                string message = $"Could not load custom background '{path}': {ex.Message}";
                CustomFailures[key] = message;
                throw new InvalidDataException(message, ex);
            }
        }
    }

    internal static long LastWriteTicks(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path).Ticks;
        }
        catch
        {
            return 0; // missing/unreadable: key changes once the file appears
        }
    }

    private static byte[] LoadAndCoverCrop(string path, int width, int height)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var image = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: true);
        if (image.Width <= 0 || image.Height <= 0)
            throw new InvalidDataException("image has no pixels");

        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Black); // flatten any transparency onto black

            double scale = Math.Max((double)width / image.Width, (double)height / image.Height);
            float drawW = (float)(image.Width * scale);
            float drawH = (float)(image.Height * scale);
            g.DrawImage(image, (width - drawW) / 2f, (height - drawH) / 2f, drawW, drawH);
        }
        return BitmapToBgra(bitmap, width, height);
    }

    private static byte[] BitmapToBgra(Bitmap bitmap, int width, int height)
    {
        var result = new byte[width * height * 4];
        BitmapData data = bitmap.LockBits(
            new Rectangle(0, 0, width, height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int rowBytes = width * 4;
            if (data.Stride == rowBytes)
            {
                Marshal.Copy(data.Scan0, result, 0, result.Length);
            }
            else
            {
                for (int y = 0; y < height; y++)
                    Marshal.Copy(data.Scan0 + y * data.Stride, result, y * rowBytes, rowBytes);
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        for (int i = 3; i < result.Length; i += 4)
            result[i] = 255; // backgrounds are opaque
        return result;
    }

    // -----------------------------------------------------------------------
    // Procedural set rendering. Geometry is expressed in fractions of the
    // frame so 720p and 1080p (or any size) share one layout. Four layout
    // styles and five screen-graphic variants cycle across the twelve
    // palettes, so every set looks distinct.
    // -----------------------------------------------------------------------

    private readonly record struct Palette(
        Color WallTop, Color WallBottom, Color Accent, Color Accent2,
        Color Floor, Color Desk, Color Screen, string Label);

    private static Color Rgb(int r, int g, int b) => Color.FromArgb(r, g, b);

    private static readonly Palette[] Palettes =
    {
        new(Rgb(8, 32, 72),    Rgb(13, 71, 140),  Rgb(0, 190, 255),   Rgb(120, 220, 255), Rgb(10, 24, 48),   Rgb(16, 28, 52),   Rgb(6, 42, 92),    "NEWS"),
        new(Rgb(38, 10, 14),   Rgb(92, 16, 24),   Rgb(255, 64, 64),   Rgb(255, 170, 80),  Rgb(26, 12, 16),   Rgb(34, 18, 22),   Rgb(70, 12, 20),   "LIVE"),
        new(Rgb(58, 44, 96),   Rgb(196, 106, 72), Rgb(255, 183, 77),  Rgb(255, 225, 160), Rgb(62, 40, 48),   Rgb(84, 52, 44),   Rgb(120, 70, 80),  "MORNING"),
        new(Rgb(6, 48, 38),    Rgb(10, 92, 64),   Rgb(64, 255, 170),  Rgb(190, 255, 90),  Rgb(8, 36, 30),    Rgb(12, 44, 38),   Rgb(8, 70, 52),    "SPORTS"),
        new(Rgb(10, 20, 44),   Rgb(24, 44, 84),   Rgb(240, 190, 80),  Rgb(90, 200, 255),  Rgb(12, 18, 34),   Rgb(20, 28, 48),   Rgb(14, 34, 70),   "FINANCE"),
        new(Rgb(10, 70, 110),  Rgb(30, 140, 190), Rgb(120, 230, 255), Rgb(255, 220, 110), Rgb(14, 52, 84),   Rgb(18, 64, 96),   Rgb(16, 100, 150), "WEATHER"),
        new(Rgb(44, 16, 64),   Rgb(96, 36, 110),  Rgb(255, 120, 200), Rgb(170, 130, 255), Rgb(36, 20, 52),   Rgb(52, 30, 70),   Rgb(74, 30, 96),   "TALK"),
        new(Rgb(8, 8, 24),     Rgb(28, 16, 64),   Rgb(0, 240, 255),   Rgb(255, 0, 180),   Rgb(10, 10, 28),   Rgb(16, 16, 40),   Rgb(20, 20, 60),   "ESPORTS"),
        new(Rgb(22, 30, 52),   Rgb(52, 64, 96),   Rgb(220, 60, 70),   Rgb(90, 150, 255),  Rgb(24, 30, 48),   Rgb(34, 40, 62),   Rgb(36, 48, 80),   "FORUM"),
        new(Rgb(52, 44, 28),   Rgb(112, 92, 54),  Rgb(255, 170, 90),  Rgb(150, 210, 140), Rgb(58, 46, 32),   Rgb(92, 68, 44),   Rgb(96, 80, 50),   "LIFESTYLE"),
        new(Rgb(48, 10, 54),   Rgb(120, 30, 84),  Rgb(255, 140, 60),  Rgb(255, 80, 180),  Rgb(40, 16, 44),   Rgb(58, 24, 58),   Rgb(92, 24, 72),   "MUSIC"),
        new(Rgb(210, 220, 232), Rgb(160, 178, 200), Rgb(30, 110, 220), Rgb(0, 180, 200),  Rgb(140, 154, 172), Rgb(44, 58, 78),  Rgb(24, 52, 96),   "STUDIO"),
    };

    private static byte[] RenderSet(int index, int width, int height)
    {
        // Render small requests (e.g. UI thumbnails) at a larger size and
        // downscale, so strokes/fonts/glows keep their proportions and no
        // GDI+ rectangle degenerates to zero size.
        if (width < 256 || height < 144)
        {
            double scale = Math.Max(512d / width, 288d / height);
            int bigW = (int)Math.Round(width * scale);
            int bigH = (int)Math.Round(height * scale);
            using Bitmap big = RenderSetBitmap(index, bigW, bigH);
            using var small = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(big, 0, 0, width, height);
            }
            return BitmapToBgra(small, width, height);
        }

        using Bitmap bitmap = RenderSetBitmap(index, width, height);
        return BitmapToBgra(bitmap, width, height);
    }

    private static Bitmap RenderSetBitmap(int index, int width, int height)
    {
        Palette p = Palettes[index];
        int style = index % 4;
        int graphic = index % 5;
        float w = width, h = height;
        float horizon = h * 0.72f;
        var back = new RectangleF(w * 0.10f, h * 0.055f, w * 0.80f, horizon - h * 0.055f);

        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        try
        {
            using var g = Graphics.FromImage(bitmap);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(p.WallBottom);

            DrawRoomShell(g, p, w, h, horizon, back);
            DrawBackWallDecor(g, p, style, w, h, back);
            DrawScreens(g, p, style, graphic, w, h);
            DrawAccentStrip(g, p, back.Left, back.Right, h * 0.635f, h);
            DrawOnAirPill(g, p, w, h);
            DrawFloor(g, p, w, h, horizon, back);
            DrawDesk(g, p, w, h);
            DrawVignette(g, w, h);
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
        return bitmap;
    }

    /// <summary>Ceiling, side walls and the gradient back wall.</summary>
    private static void DrawRoomShell(Graphics g, Palette p, float w, float h, float horizon, RectangleF back)
    {
        // Ceiling
        using (var brush = new LinearGradientBrush(
                   new RectangleF(0, 0, w, back.Top + 1),
                   Shade(p.WallTop, 0.45f), Shade(p.WallTop, 0.85f),
                   LinearGradientMode.Vertical))
        {
            g.FillPolygon(brush, new[]
            {
                new PointF(0, 0), new PointF(w, 0),
                new PointF(back.Right, back.Top), new PointF(back.Left, back.Top),
            });
        }
        // Ceiling light strips running toward the back wall.
        foreach (float fx in new[] { 0.22f, 0.50f, 0.78f })
        {
            float topX = w * fx;
            float backX = back.Left + back.Width * fx;
            DrawGlowLine(g, p.Accent, topX, 0, backX, back.Top, Math.Max(2f, h * 0.006f));
        }

        // Side walls (floor polygon drawn later covers their lower part).
        DrawSideWall(g, p, w, h, horizon, back, left: true);
        DrawSideWall(g, p, w, h, horizon, back, left: false);

        // Back wall gradient + subtle panel seams.
        using (var brush = new LinearGradientBrush(back, p.WallTop, p.WallBottom,
                   LinearGradientMode.Vertical))
        {
            g.FillRectangle(brush, back);
        }
        using var seamPen = new Pen(Color.FromArgb(36, 255, 255, 255), 1f);
        using var seamDark = new Pen(Color.FromArgb(40, 0, 0, 0), 1f);
        for (int i = 1; i < 8; i++)
        {
            float x = back.Left + back.Width * i / 8f;
            g.DrawLine(seamDark, x, back.Top, x, horizon);
            g.DrawLine(seamPen, x + 1, back.Top, x + 1, horizon);
        }
        using var edgePen = new Pen(WithAlpha(p.Accent, 110), Math.Max(1.5f, h * 0.003f));
        g.DrawLine(edgePen, back.Left, back.Top, back.Left, horizon);
        g.DrawLine(edgePen, back.Right, back.Top, back.Right, horizon);
    }

    private static void DrawSideWall(Graphics g, Palette p, float w, float h, float horizon,
        RectangleF back, bool left)
    {
        PointF[] points = left
            ? new[] { new PointF(0, 0), new PointF(back.Left, back.Top), new PointF(back.Left, horizon), new PointF(0, h) }
            : new[] { new PointF(w, 0), new PointF(back.Right, back.Top), new PointF(back.Right, horizon), new PointF(w, h) };
        var bounds = new RectangleF(left ? 0 : back.Right, 0, left ? back.Left : w - back.Right, h);
        using var brush = new LinearGradientBrush(bounds,
            Shade(p.WallBottom, left ? 0.35f : 0.75f),
            Shade(p.WallBottom, left ? 0.75f : 0.35f),
            LinearGradientMode.Horizontal);
        g.FillPolygon(brush, points);

        // Vertical light slot following the wall's perspective.
        float t = 0.45f;
        float slotTopX = left ? back.Left * t : w - (w - back.Right) * t;
        float slotTopY = back.Top * t;
        float slotBottomX = slotTopX;
        DrawGlowLine(g, p.Accent2, slotTopX, slotTopY, slotBottomX, horizon + (h - horizon) * 0.35f,
            Math.Max(2f, h * 0.008f));
    }

    /// <summary>Style-specific wall decoration behind the screens.</summary>
    private static void DrawBackWallDecor(Graphics g, Palette p, int style, float w, float h, RectangleF back)
    {
        switch (style)
        {
            case 2: // concentric rings behind the main screen
            {
                float cx = w * 0.5f, cy = h * 0.35f;
                for (int i = 0; i < 4; i++)
                {
                    float rx = w * (0.20f + i * 0.055f);
                    float ry = rx * 0.52f;
                    using var pen = new Pen(WithAlpha(i % 2 == 0 ? p.Accent : p.Accent2, 90 - i * 16),
                        Math.Max(2f, h * 0.006f));
                    g.DrawEllipse(pen, cx - rx, cy - ry, rx * 2, ry * 2);
                }
                break;
            }
            case 3: // diagonal slats clipped to the back wall
            {
                GraphicsState state = g.Save();
                g.SetClip(back);
                float band = w * 0.045f;
                for (int i = -6; i < 26; i++)
                {
                    float x = back.Left + i * band * 2f;
                    using var brush = new SolidBrush(WithAlpha(
                        i % 2 == 0 ? p.Accent : p.Accent2, i % 2 == 0 ? 34 : 20));
                    g.FillPolygon(brush, new[]
                    {
                        new PointF(x, back.Bottom),
                        new PointF(x + band, back.Bottom),
                        new PointF(x + band + back.Height * 0.45f, back.Top),
                        new PointF(x + back.Height * 0.45f, back.Top),
                    });
                }
                g.Restore(state);
                break;
            }
            default:
                // Soft radial halo behind the main screen.
                using (var path = new GraphicsPath())
                {
                    float rx = w * 0.34f, ry = h * 0.34f;
                    path.AddEllipse(w * 0.5f - rx, h * 0.36f - ry, rx * 2, ry * 2);
                    using var brush = new PathGradientBrush(path)
                    {
                        CenterColor = WithAlpha(p.Accent, 70),
                        SurroundColors = new[] { WithAlpha(p.Accent, 0) },
                    };
                    g.FillPath(brush, path);
                }
                break;
        }
    }

    private static void DrawScreens(Graphics g, Palette p, int style, int graphic, float w, float h)
    {
        switch (style)
        {
            case 0: // one hero screen flanked by light columns
                DrawLightColumn(g, p, w * 0.155f, h * 0.14f, h * 0.62f, w * 0.022f);
                DrawLightColumn(g, p, w * 0.823f, h * 0.14f, h * 0.62f, w * 0.022f);
                DrawScreen(g, p, new RectangleF(w * 0.235f, h * 0.13f, w * 0.53f, h * 0.45f), graphic, p.Label);
                break;
            case 1: // three-panel video wall
                DrawScreen(g, p, new RectangleF(w * 0.135f, h * 0.17f, w * 0.145f, h * 0.37f), graphic + 1, null);
                DrawScreen(g, p, new RectangleF(w * 0.72f, h * 0.17f, w * 0.145f, h * 0.37f), graphic + 2, null);
                DrawScreen(g, p, new RectangleF(w * 0.30f, h * 0.12f, w * 0.40f, h * 0.46f), graphic, p.Label);
                DrawLightColumn(g, p, w * 0.108f, h * 0.15f, h * 0.60f, w * 0.012f);
                DrawLightColumn(g, p, w * 0.88f, h * 0.15f, h * 0.60f, w * 0.012f);
                break;
            case 2: // hero screen with angled side screens
                DrawRotatedScreen(g, p, new RectangleF(w * 0.115f, h * 0.21f, w * 0.13f, h * 0.29f), graphic + 3, -5f);
                DrawRotatedScreen(g, p, new RectangleF(w * 0.755f, h * 0.21f, w * 0.13f, h * 0.29f), graphic + 4, 5f);
                DrawScreen(g, p, new RectangleF(w * 0.26f, h * 0.14f, w * 0.48f, h * 0.42f), graphic, p.Label);
                break;
            default: // hero screen with horizontal light bars either side
                foreach (float fy in new[] { 0.22f, 0.32f, 0.42f })
                {
                    DrawGlowLine(g, p.Accent, w * 0.13f, h * fy, w * 0.255f, h * fy, Math.Max(2f, h * 0.010f));
                    DrawGlowLine(g, p.Accent, w * 0.745f, h * fy, w * 0.87f, h * fy, Math.Max(2f, h * 0.010f));
                }
                DrawScreen(g, p, new RectangleF(w * 0.28f, h * 0.15f, w * 0.44f, h * 0.40f), graphic, p.Label);
                break;
        }
    }

    private static void DrawRotatedScreen(Graphics g, Palette p, RectangleF rect, int graphic, float degrees)
    {
        GraphicsState state = g.Save();
        float cx = rect.Left + rect.Width / 2f, cy = rect.Top + rect.Height / 2f;
        g.TranslateTransform(cx, cy);
        g.RotateTransform(degrees);
        g.TranslateTransform(-cx, -cy);
        DrawScreen(g, p, rect, graphic, null);
        g.Restore(state);
    }

    /// <summary>A glowing studio screen: bezel, gradient face, abstract graphic, lower-third bar.</summary>
    private static void DrawScreen(Graphics g, Palette p, RectangleF rect, int graphic, string? label)
    {
        float radius = Math.Min(rect.Width, rect.Height) * 0.045f;

        // Halo glow
        for (int i = 3; i >= 1; i--)
        {
            float pad = rect.Height * 0.028f * i;
            using var glow = new SolidBrush(WithAlpha(p.Accent, 26));
            using var path = RoundedRect(Inflate(rect, pad), radius + pad);
            g.FillPath(glow, path);
        }

        // Bezel
        using (var bezel = new SolidBrush(Shade(p.Screen, 0.30f)))
        using (var path = RoundedRect(rect, radius))
            g.FillPath(bezel, path);
        using (var pen = new Pen(WithAlpha(p.Accent, 210), Math.Max(1.5f, rect.Height * 0.008f)))
        using (var path = RoundedRect(rect, radius))
            g.DrawPath(pen, path);

        float inset = Math.Max(3f, rect.Height * 0.022f);
        RectangleF inner = Inflate(rect, -inset);
        using (var brush = new LinearGradientBrush(inner,
                   Tint(p.Screen, 0.22f), Shade(p.Screen, 0.55f), 45f))
        using (var path = RoundedRect(inner, radius * 0.8f))
            g.FillPath(brush, path);

        GraphicsState state = g.Save();
        using (var clip = RoundedRect(inner, radius * 0.8f))
            g.SetClip(clip);
        DrawScreenGraphic(g, p, inner, ((graphic % 5) + 5) % 5);

        // Glass sheen
        using (var sheen = new SolidBrush(Color.FromArgb(26, 255, 255, 255)))
        {
            g.FillPolygon(sheen, new[]
            {
                new PointF(inner.Left, inner.Top),
                new PointF(inner.Left + inner.Width * 0.55f, inner.Top),
                new PointF(inner.Left + inner.Width * 0.25f, inner.Bottom),
                new PointF(inner.Left, inner.Bottom),
            });
        }

        // Lower-third bar with label (or fake text lines on side screens).
        float barH = inner.Height * 0.13f;
        var bar = new RectangleF(inner.Left, inner.Bottom - barH, inner.Width, barH);
        using (var barBrush = new SolidBrush(Color.FromArgb(150, 0, 0, 0)))
            g.FillRectangle(barBrush, bar);
        using (var accentBrush = new SolidBrush(p.Accent))
            g.FillRectangle(accentBrush, bar.Left, bar.Top, inner.Width * 0.035f, barH);

        if (label is not null)
        {
            string spaced = string.Join(" ", label.ToCharArray());
            float fontSize = Math.Min(barH * 0.52f,
                inner.Width * 0.62f / Math.Max(1f, spaced.Length * 0.72f));
            using var font = new Font(FontFamily.GenericSansSerif, Math.Max(8f, fontSize),
                FontStyle.Bold, GraphicsUnit.Pixel);
            using var textBrush = new SolidBrush(Color.FromArgb(235, 255, 255, 255));
            using var format = new StringFormat
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
            };
            var textRect = new RectangleF(bar.Left + inner.Width * 0.065f, bar.Top,
                bar.Width * 0.9f, barH);
            g.DrawString(spaced, font, textBrush, textRect, format);
        }
        else
        {
            using var lineBrush = new SolidBrush(Color.FromArgb(170, 255, 255, 255));
            float lineH = Math.Max(2f, barH * 0.16f);
            g.FillRectangle(lineBrush, bar.Left + inner.Width * 0.08f,
                bar.Top + barH * 0.28f, inner.Width * 0.55f, lineH);
            using var faint = new SolidBrush(Color.FromArgb(100, 255, 255, 255));
            g.FillRectangle(faint, bar.Left + inner.Width * 0.08f,
                bar.Top + barH * 0.58f, inner.Width * 0.38f, lineH);
        }
        g.Restore(state);
    }

    /// <summary>Abstract broadcast graphics for screen faces, chosen by variant 0..4.</summary>
    private static void DrawScreenGraphic(Graphics g, Palette p, RectangleF r, int variant)
    {
        float cx = r.Left + r.Width / 2f, cy = r.Top + r.Height * 0.44f;
        switch (variant)
        {
            case 0: // globe: concentric circles + lat/long ellipses + dot field
            {
                float rad = Math.Min(r.Width, r.Height) * 0.34f;
                for (int i = 3; i >= 1; i--)
                {
                    using var pen = new Pen(WithAlpha(p.Accent, 60 + (3 - i) * 50),
                        Math.Max(1.5f, r.Height * 0.008f));
                    float rr = rad * i / 3f;
                    g.DrawEllipse(pen, cx - rr, cy - rr, rr * 2, rr * 2);
                }
                using var thin = new Pen(WithAlpha(p.Accent2, 150), Math.Max(1f, r.Height * 0.005f));
                g.DrawEllipse(thin, cx - rad * 0.45f, cy - rad, rad * 0.9f, rad * 2);
                g.DrawEllipse(thin, cx - rad, cy - rad * 0.45f, rad * 2, rad * 0.9f);
                g.DrawLine(thin, cx - rad, cy, cx + rad, cy);
                using var dot = new SolidBrush(WithAlpha(p.Accent2, 220));
                float dotR = Math.Max(2f, r.Height * 0.012f);
                foreach ((float dx, float dy) in new[]
                         { (-0.55f, -0.3f), (0.2f, -0.55f), (0.6f, 0.15f), (-0.25f, 0.45f), (0.35f, 0.6f) })
                    g.FillEllipse(dot, cx + dx * rad - dotR, cy + dy * rad - dotR, dotR * 2, dotR * 2);
                break;
            }
            case 1: // bar chart with trend line
            {
                float baseY = r.Top + r.Height * 0.78f;
                float chartW = r.Width * 0.72f, chartX = r.Left + r.Width * 0.14f;
                float[] heights = { 0.30f, 0.48f, 0.38f, 0.62f, 0.55f, 0.80f, 0.72f, 0.95f };
                float slot = chartW / heights.Length;
                var trend = new PointF[heights.Length];
                for (int i = 0; i < heights.Length; i++)
                {
                    float bh = heights[i] * r.Height * 0.55f;
                    var barRect = new RectangleF(chartX + i * slot + slot * 0.18f, baseY - bh,
                        slot * 0.64f, bh);
                    using var brush = new LinearGradientBrush(barRect,
                        WithAlpha(p.Accent2, 235), WithAlpha(p.Accent, 160),
                        LinearGradientMode.Vertical);
                    g.FillRectangle(brush, barRect);
                    trend[i] = new PointF(barRect.Left + barRect.Width / 2f, barRect.Top - r.Height * 0.03f);
                }
                using var trendPen = new Pen(Color.FromArgb(230, 255, 255, 255),
                    Math.Max(2f, r.Height * 0.010f)) { LineJoin = LineJoin.Round };
                g.DrawLines(trendPen, trend);
                using var axis = new Pen(WithAlpha(p.Accent, 200), Math.Max(1.5f, r.Height * 0.006f));
                g.DrawLine(axis, chartX - slot * 0.3f, baseY, chartX + chartW + slot * 0.3f, baseY);
                break;
            }
            case 2: // audio waveform over a faint grid
            {
                using var grid = new Pen(Color.FromArgb(40, 255, 255, 255), 1f);
                for (int i = 1; i < 6; i++)
                {
                    float y = r.Top + r.Height * i / 6f;
                    g.DrawLine(grid, r.Left, y, r.Right, y);
                }
                int points = 72;
                var wave = new PointF[points];
                for (int i = 0; i < points; i++)
                {
                    float t = i / (float)(points - 1);
                    float amp = (float)(Math.Sin(t * Math.PI * 6) * 0.55 +
                                        Math.Sin(t * Math.PI * 17 + 1.3) * 0.30) *
                                (0.35f + 0.65f * (float)Math.Sin(t * Math.PI));
                    wave[i] = new PointF(r.Left + r.Width * (0.06f + 0.88f * t),
                        cy + amp * r.Height * 0.30f);
                }
                using var glowPen = new Pen(WithAlpha(p.Accent, 90), Math.Max(5f, r.Height * 0.030f))
                    { LineJoin = LineJoin.Round };
                using var wavePen = new Pen(WithAlpha(p.Accent2, 240), Math.Max(2f, r.Height * 0.011f))
                    { LineJoin = LineJoin.Round };
                g.DrawLines(glowPen, wave);
                g.DrawLines(wavePen, wave);
                break;
            }
            case 3: // dotted world-map-ish blob field
            {
                int cols = 26, rows = 13;
                float cellW = r.Width * 0.84f / cols, cellH = r.Height * 0.62f / rows;
                float startX = r.Left + r.Width * 0.08f, startY = r.Top + r.Height * 0.12f;
                for (int row = 0; row < rows; row++)
                {
                    for (int col = 0; col < cols; col++)
                    {
                        float nx = col / (float)(cols - 1) * 2f - 1f;
                        float ny = row / (float)(rows - 1) * 2f - 1f;
                        // Two continent-ish blobs via a deterministic field.
                        double field = Math.Sin(nx * 3.1 + ny * 1.7) + Math.Cos(ny * 4.3 - nx * 1.2)
                                       - (nx * nx + ny * ny) * 1.15;
                        if (field < 0.15)
                            continue;
                        int alpha = (int)Math.Clamp(90 + field * 110, 60, 235);
                        float dotR = Math.Min(cellW, cellH) * (field > 0.9 ? 0.34f : 0.26f);
                        using var brush = new SolidBrush(WithAlpha(
                            (col + row) % 7 == 0 ? p.Accent2 : p.Accent, alpha));
                        float x = startX + col * cellW + cellW / 2f;
                        float y = startY + row * cellH + cellH / 2f;
                        g.FillEllipse(brush, x - dotR, y - dotR, dotR * 2, dotR * 2);
                    }
                }
                break;
            }
            default: // sunrise: sun disc, horizon bands, rays
            {
                float rad = Math.Min(r.Width, r.Height) * 0.26f;
                float sunY = r.Top + r.Height * 0.52f;
                using var rayPen = new Pen(WithAlpha(p.Accent2, 110), Math.Max(2f, r.Height * 0.010f));
                for (int i = 0; i < 9; i++)
                {
                    double angle = Math.PI * (0.08 + i * 0.105);
                    float x1 = cx + (float)Math.Cos(angle) * rad * 1.25f;
                    float y1 = sunY - (float)Math.Sin(angle) * rad * 1.25f;
                    float x2 = cx + (float)Math.Cos(angle) * rad * 1.65f;
                    float y2 = sunY - (float)Math.Sin(angle) * rad * 1.65f;
                    g.DrawLine(rayPen, x1, y1, x2, y2);
                }
                using (var sunBrush = new LinearGradientBrush(
                           new RectangleF(cx - rad, sunY - rad, rad * 2, rad * 2),
                           p.Accent2, p.Accent, LinearGradientMode.Vertical))
                    g.FillEllipse(sunBrush, cx - rad, sunY - rad, rad * 2, rad * 2);
                for (int i = 0; i < 4; i++)
                {
                    float y = sunY + r.Height * (0.06f + i * 0.07f);
                    float halfW = r.Width * (0.30f + i * 0.07f);
                    using var band = new SolidBrush(WithAlpha(p.Accent, 150 - i * 30));
                    float bandH = Math.Max(2f, r.Height * 0.016f);
                    g.FillRectangle(band, cx - halfW, y, halfW * 2, bandH);
                }
                break;
            }
        }
    }

    private static void DrawLightColumn(Graphics g, Palette p, float x, float yTop, float yBottom, float width)
    {
        var rect = new RectangleF(x, yTop, width, yBottom - yTop);
        for (int i = 3; i >= 1; i--)
        {
            float pad = width * 0.9f * i;
            using var glow = new SolidBrush(WithAlpha(p.Accent, 30));
            using var path = RoundedRect(Inflate(rect, pad), width);
            g.FillPath(glow, path);
        }
        using (var brush = new LinearGradientBrush(rect,
                   Tint(p.Accent, 0.55f), p.Accent, LinearGradientMode.Vertical))
        using (var path = RoundedRect(rect, width / 2f))
            g.FillPath(brush, path);
        // Segment breaks
        using var breakPen = new Pen(Color.FromArgb(120, 0, 0, 0), Math.Max(1.5f, width * 0.12f));
        for (int i = 1; i < 6; i++)
        {
            float y = yTop + (yBottom - yTop) * i / 6f;
            g.DrawLine(breakPen, x, y, x + width, y);
        }
    }

    private static void DrawAccentStrip(Graphics g, Palette p, float x1, float x2, float y, float h)
    {
        DrawGlowLine(g, p.Accent, x1, y, x2, y, Math.Max(2.5f, h * 0.007f));
    }

    private static void DrawOnAirPill(Graphics g, Palette p, float w, float h)
    {
        float pillW = w * 0.075f, pillH = h * 0.030f;
        var rect = new RectangleF(w * 0.5f - pillW / 2f, h * 0.068f, pillW, pillH);
        using (var glow = new SolidBrush(WithAlpha(p.Accent, 60)))
        using (var path = RoundedRect(Inflate(rect, pillH * 0.5f), pillH))
            g.FillPath(glow, path);
        using (var brush = new SolidBrush(Shade(p.Screen, 0.35f)))
        using (var path = RoundedRect(rect, pillH / 2f))
            g.FillPath(brush, path);
        using (var pen = new Pen(WithAlpha(p.Accent, 220), Math.Max(1.5f, h * 0.003f)))
        using (var path = RoundedRect(rect, pillH / 2f))
            g.DrawPath(pen, path);
        float dotR = pillH * 0.22f;
        using var dot = new SolidBrush(p.Accent);
        g.FillEllipse(dot, rect.Left + pillW * 0.16f - dotR, rect.Top + pillH / 2f - dotR,
            dotR * 2, dotR * 2);
        using var bar = new SolidBrush(Color.FromArgb(220, 255, 255, 255));
        g.FillRectangle(bar, rect.Left + pillW * 0.34f, rect.Top + pillH * 0.38f,
            pillW * 0.48f, pillH * 0.24f);
    }

    /// <summary>Glossy studio floor with perspective grid and accent reflection.</summary>
    private static void DrawFloor(Graphics g, Palette p, float w, float h, float horizon, RectangleF back)
    {
        var floorPoly = new[]
        {
            new PointF(0, h), new PointF(w, h),
            new PointF(back.Right, horizon), new PointF(back.Left, horizon),
        };
        using (var brush = new LinearGradientBrush(
                   new RectangleF(0, horizon, w, h - horizon),
                   Tint(p.Floor, 0.18f), Shade(p.Floor, 0.45f),
                   LinearGradientMode.Vertical))
            g.FillPolygon(brush, floorPoly);

        // Horizon light line where wall meets floor.
        DrawGlowLine(g, p.Accent, back.Left, horizon, back.Right, horizon,
            Math.Max(2f, h * 0.005f));

        GraphicsState state = g.Save();
        using (var clipPath = new GraphicsPath())
        {
            clipPath.AddPolygon(floorPoly);
            g.SetClip(clipPath);
        }

        // Reflection glow under the screens.
        using (var path = new GraphicsPath())
        {
            float rx = w * 0.30f, ry = (h - horizon) * 0.42f;
            float cy = horizon + (h - horizon) * 0.30f;
            path.AddEllipse(w * 0.5f - rx, cy - ry, rx * 2, ry * 2);
            using var brush = new PathGradientBrush(path)
            {
                CenterColor = WithAlpha(p.Accent, 85),
                SurroundColors = new[] { WithAlpha(p.Accent, 0) },
            };
            g.FillPath(brush, path);
        }

        // Perspective lines converging on the vanishing point.
        using var linePen = new Pen(WithAlpha(p.Accent, 64), Math.Max(1f, h * 0.0022f));
        for (int i = -6; i <= 6; i++)
        {
            float bottomX = w * 0.5f + i * w * 0.16f;
            g.DrawLine(linePen, w * 0.5f, horizon, bottomX, h);
        }
        // Cross lines, spacing opening up toward the camera.
        for (int i = 1; i <= 6; i++)
        {
            float t = i / 6f;
            float y = horizon + (h - horizon) * t * t;
            float halfW = back.Width / 2f + (w / 2f - back.Width / 2f) * t * t;
            using var crossPen = new Pen(WithAlpha(p.Accent, 44 + i * 8),
                Math.Max(1f, h * 0.0022f));
            g.DrawLine(crossPen, w * 0.5f - halfW, y, w * 0.5f + halfW, y);
        }
        g.Restore(state);
    }

    /// <summary>Anchor desk silhouette with glowing edge, emblem and desk monitors.</summary>
    private static void DrawDesk(Graphics g, Palette p, float w, float h)
    {
        float left = w * 0.285f, right = w * 0.715f;
        float topBackY = h * 0.800f;    // far edge of the desktop
        float topFrontY = h * 0.848f;   // near edge of the desktop
        float bottomY = h * 0.988f;
        float inset = w * 0.038f;       // desktop overhang / perspective inset

        // Floor shadow
        using (var path = new GraphicsPath())
        {
            path.AddEllipse(left - w * 0.03f, bottomY - h * 0.035f,
                (right - left) + w * 0.06f, h * 0.055f);
            using var brush = new PathGradientBrush(path)
            {
                CenterColor = Color.FromArgb(150, 0, 0, 0),
                SurroundColors = new[] { Color.FromArgb(0, 0, 0, 0) },
            };
            g.FillPath(brush, path);
        }

        // Desk monitors (silhouettes with lit screens) at either end.
        DrawDeskMonitor(g, p, w * 0.335f, topBackY, w * 0.072f, h * 0.052f);
        DrawDeskMonitor(g, p, w * 0.593f, topBackY, w * 0.072f, h * 0.052f);

        // Front face
        var front = new[]
        {
            new PointF(left, topFrontY), new PointF(right, topFrontY),
            new PointF(right - inset * 0.4f, bottomY), new PointF(left + inset * 0.4f, bottomY),
        };
        using (var brush = new LinearGradientBrush(
                   new RectangleF(left, topFrontY, right - left, bottomY - topFrontY),
                   Tint(p.Desk, 0.16f), Shade(p.Desk, 0.45f),
                   LinearGradientMode.Vertical))
            g.FillPolygon(brush, front);

        // Desktop surface
        var top = new[]
        {
            new PointF(left + inset, topBackY), new PointF(right - inset, topBackY),
            new PointF(right, topFrontY), new PointF(left, topFrontY),
        };
        using (var brush = new LinearGradientBrush(
                   new RectangleF(left, topBackY, right - left, topFrontY - topBackY),
                   Tint(p.Desk, 0.38f), Tint(p.Desk, 0.10f),
                   LinearGradientMode.Vertical))
            g.FillPolygon(brush, top);

        // Glowing strip under the desktop's front edge.
        DrawGlowLine(g, p.Accent, left + w * 0.012f, topFrontY + h * 0.008f,
            right - w * 0.012f, topFrontY + h * 0.008f, Math.Max(2.5f, h * 0.007f));

        // Front panel seams + centre emblem ring.
        using var seam = new Pen(Color.FromArgb(70, 0, 0, 0), Math.Max(1.5f, h * 0.003f));
        foreach (float fx in new[] { 0.36f, 0.64f })
        {
            float x = w * fx;
            g.DrawLine(seam, x, topFrontY + h * 0.025f, x, bottomY - h * 0.015f);
        }
        float emblemR = h * 0.034f;
        float emblemCx = w * 0.5f, emblemCy = (topFrontY + bottomY) / 2f + h * 0.012f;
        using (var ring = new Pen(WithAlpha(p.Accent, 230), Math.Max(2f, h * 0.006f)))
            g.DrawEllipse(ring, emblemCx - emblemR, emblemCy - emblemR, emblemR * 2, emblemR * 2);
        using (var core = new SolidBrush(WithAlpha(p.Accent2, 235)))
        {
            float coreR = emblemR * 0.38f;
            g.FillEllipse(core, emblemCx - coreR, emblemCy - coreR, coreR * 2, coreR * 2);
        }
    }

    private static void DrawDeskMonitor(Graphics g, Palette p, float x, float deskTopY, float width, float height)
    {
        var rect = new RectangleF(x, deskTopY - height, width, height);
        using (var body = new SolidBrush(Shade(p.Desk, 0.30f)))
        using (var path = RoundedRect(rect, height * 0.08f))
            g.FillPath(body, path);
        RectangleF inner = Inflate(rect, -Math.Max(2f, height * 0.07f));
        using (var screen = new LinearGradientBrush(inner,
                   WithAlpha(Tint(p.Screen, 0.35f), 235), WithAlpha(p.Accent, 200), 45f))
            g.FillRectangle(screen, inner);
        using var stand = new Pen(Shade(p.Desk, 0.25f), Math.Max(2f, height * 0.09f));
        g.DrawLine(stand, x + width / 2f, deskTopY - height * 0.02f, x + width / 2f, deskTopY + height * 0.10f);
    }

    private static void DrawVignette(Graphics g, float w, float h)
    {
        using var path = new GraphicsPath();
        path.AddEllipse(-w * 0.22f, -h * 0.30f, w * 1.44f, h * 1.60f);
        using var brush = new PathGradientBrush(path)
        {
            CenterColor = Color.FromArgb(0, 0, 0, 0),
            SurroundColors = new[] { Color.FromArgb(115, 0, 0, 0) },
        };
        g.FillRectangle(brush, 0, 0, w, h);
    }

    /// <summary>Line with a soft halo: wide translucent passes under a bright core.</summary>
    private static void DrawGlowLine(Graphics g, Color color,
        float x1, float y1, float x2, float y2, float coreWidth)
    {
        using var halo = new Pen(WithAlpha(color, 46), coreWidth * 4.5f)
            { StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var mid = new Pen(WithAlpha(color, 110), coreWidth * 2.2f)
            { StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var core = new Pen(WithAlpha(Tint(color, 0.35f), 235), coreWidth)
            { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(halo, x1, y1, x2, y2);
        g.DrawLine(mid, x1, y1, x2, y2);
        g.DrawLine(core, x1, y1, x2, y2);
    }

    private static GraphicsPath RoundedRect(RectangleF rect, float radius)
    {
        radius = Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2f);
        var path = new GraphicsPath();
        if (radius <= 0.5f)
        {
            path.AddRectangle(rect);
            return path;
        }
        float d = radius * 2f;
        path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static RectangleF Inflate(RectangleF rect, float pad) =>
        new(rect.Left - pad, rect.Top - pad, rect.Width + pad * 2, rect.Height + pad * 2);

    private static Color WithAlpha(Color color, int alpha) =>
        Color.FromArgb(Math.Clamp(alpha, 0, 255), color.R, color.G, color.B);

    /// <summary>Scale toward black (factor &lt; 1 darkens).</summary>
    private static Color Shade(Color color, float factor) => Color.FromArgb(
        (int)Math.Clamp(color.R * factor, 0, 255),
        (int)Math.Clamp(color.G * factor, 0, 255),
        (int)Math.Clamp(color.B * factor, 0, 255));

    /// <summary>Mix toward white by <paramref name="amount"/> (0..1).</summary>
    private static Color Tint(Color color, float amount) => Color.FromArgb(
        (int)Math.Clamp(color.R + (255 - color.R) * amount, 0, 255),
        (int)Math.Clamp(color.G + (255 - color.G) * amount, 0, 255),
        (int)Math.Clamp(color.B + (255 - color.B) * amount, 0, 255));
}

/// <summary>
/// Chroma-key (green/blue screen) compositing. Alpha is derived from the
/// colour distance to the key colour — mostly chrominance (CbCr) with a
/// smaller luminance term, so unevenly lit screens still key cleanly —
/// run through a smoothstep between tolerance and tolerance+softness.
/// Key-colour spill is suppressed on edge and foreground pixels.
/// Stateless and thread-safe.
/// </summary>
public static class ChromaKey
{
    /// <summary>
    /// Composite <paramref name="frame"/> over <paramref name="background"/>
    /// in place. Both are BGRA buffers of <paramref name="width"/>x
    /// <paramref name="height"/>; the background is only read. Output alpha
    /// is 255 everywhere.
    /// </summary>
    /// <param name="keyB">Blue component of the key (screen) colour.</param>
    /// <param name="keyG">Green component of the key (screen) colour.</param>
    /// <param name="keyR">Red component of the key (screen) colour.</param>
    /// <param name="tolerance">
    /// 0..1: colour distance at/below which pixels are fully transparent.
    /// </param>
    /// <param name="softness">
    /// 0..1: width of the smooth alpha ramp above the tolerance; 0 is a hard edge.
    /// </param>
    public static void Composite(byte[] frame, byte[] background, int width, int height,
        byte keyB, byte keyG, byte keyR, double tolerance, double softness)
    {
        EffectGuard.ValidateFrame(frame, width, height, nameof(frame));
        EffectGuard.ValidateFrame(background, width, height, nameof(background));

        float tol = (float)EffectGuard.Clamp01(tolerance);
        float soft = Math.Max((float)EffectGuard.Clamp01(softness), 0.0001f);
        float edgeEnd = tol + soft;
        // Despill fades out a little beyond the alpha ramp.
        float spillEnd = edgeEnd + 0.20f;

        const float inv255 = 1f / 255f;
        float kr = keyR * inv255, kg = keyG * inv255, kb = keyB * inv255;
        float keyY = 0.299f * kr + 0.587f * kg + 0.114f * kb;
        float keyCb = 0.564f * (kb - keyY);
        float keyCr = 0.713f * (kr - keyY);

        // Which channel dominates the key colour (for despill)? 0=B, 1=G, 2=R,
        // -1 when the key is too neutral for despill to make sense.
        int dominant = -1;
        if (keyG > keyR + 24 && keyG > keyB + 24) dominant = 1;
        else if (keyB > keyR + 24 && keyB > keyG + 24) dominant = 0;
        else if (keyR > keyG + 24 && keyR > keyB + 24) dominant = 2;

        Parallel.For(0, height, y =>
        {
            int i = y * width * 4;
            int rowEnd = i + width * 4;
            for (; i < rowEnd; i += 4)
            {
                float b = frame[i], g = frame[i + 1], r = frame[i + 2];
                float nr = r * inv255, ng = g * inv255, nb = b * inv255;
                float lum = 0.299f * nr + 0.587f * ng + 0.114f * nb;
                float dCb = 0.564f * (nb - lum) - keyCb;
                float dCr = 0.713f * (nr - lum) - keyCr;
                float dY = (lum - keyY) * 0.35f;
                float dist = MathF.Sqrt(dCb * dCb + dCr * dCr + dY * dY);

                float alpha = SmoothStep(tol, edgeEnd, dist);
                if (alpha <= 0f)
                {
                    frame[i] = background[i];
                    frame[i + 1] = background[i + 1];
                    frame[i + 2] = background[i + 2];
                    frame[i + 3] = 255;
                    continue;
                }

                // Despill: pull the dominant key channel down toward the
                // stronger of the other two, hardest where the pixel is
                // semi-transparent or close to the key colour (fringes,
                // hair edges, screen reflections on skin/clothing).
                if (dominant >= 0)
                {
                    float keyness = 1f - SmoothStep(tol, spillEnd, dist);
                    float strength = Math.Max(1f - alpha, keyness * 0.8f) * 0.9f;
                    if (strength > 0.01f)
                    {
                        switch (dominant)
                        {
                            case 1:
                            {
                                float excess = g - Math.Max(r, b);
                                if (excess > 0f) g -= excess * strength;
                                break;
                            }
                            case 0:
                            {
                                float excess = b - Math.Max(r, g);
                                if (excess > 0f) b -= excess * strength;
                                break;
                            }
                            default:
                            {
                                float excess = r - Math.Max(g, b);
                                if (excess > 0f) r -= excess * strength;
                                break;
                            }
                        }
                    }
                }

                if (alpha >= 1f)
                {
                    frame[i] = EffectGuard.ToByte(b);
                    frame[i + 1] = EffectGuard.ToByte(g);
                    frame[i + 2] = EffectGuard.ToByte(r);
                }
                else
                {
                    float inv = 1f - alpha;
                    frame[i] = EffectGuard.ToByte(b * alpha + background[i] * inv);
                    frame[i + 1] = EffectGuard.ToByte(g * alpha + background[i + 1] * inv);
                    frame[i + 2] = EffectGuard.ToByte(r * alpha + background[i + 2] * inv);
                }
                frame[i + 3] = 255;
            }
        });
    }

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}

/// <summary>
/// The per-input effect pipeline. Order: chroma key over the selected
/// virtual set (if enabled), then colour grade — a .cube LUT if one is set,
/// otherwise the named built-in look. LUTs and custom backgrounds are cached
/// by path + last-write time, failures included, so a bad file is never
/// retried (or re-thrown) every frame. Thread-safe; returns immediately when
/// nothing is enabled.
/// </summary>
public static class FrameEffects
{
    /// <summary>VirtualSetIndex value meaning "custom image background".</summary>
    private const int CustomSetIndex = 12;

    // A null payload inside the holder = load failed for that path+mtime;
    // don't retry until the file changes. (Holders rather than bare null
    // values keep the ConcurrentDictionary semantics unambiguous.)
    private sealed class CacheEntry<T> where T : class
    {
        public CacheEntry(T? value) => Value = value;
        public T? Value { get; }
    }

    private static readonly ConcurrentDictionary<(string Path, long WriteTicks), CacheEntry<CubeLut>> LutCache = new();
    private static readonly ConcurrentDictionary<(string Path, long WriteTicks, int Width, int Height), CacheEntry<byte[]>> CustomCache = new();

    /// <summary>
    /// Apply the input's configured effects to a BGRA frame in place.
    /// <see cref="InputSource.LutIntensity"/> is the grade strength for both
    /// the LUT and the built-in look. A custom background that fails to load
    /// skips chroma keying silently (the raw frame passes through).
    /// </summary>
    public static void Apply(InputSource input, byte[] frame, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(frame);

        // Snapshot settings once so a mid-frame UI change can't tear.
        bool chromaEnabled = input.ChromaEnabled;
        int setIndex = input.VirtualSetIndex;
        string? lutPath = input.LutPath;
        string? lookName = input.LookName;
        float intensity = EffectGuard.Clamp01((float)input.LutIntensity);

        bool doChroma = chromaEnabled && setIndex >= 0;
        bool hasLut = !string.IsNullOrWhiteSpace(lutPath);
        bool hasLook = !hasLut
                       && !string.IsNullOrWhiteSpace(lookName)
                       && !string.Equals(lookName, "None", StringComparison.OrdinalIgnoreCase);
        bool doGrade = (hasLut || hasLook) && intensity > 0f;

        if (!doChroma && !doGrade)
            return; // fast path: nothing enabled

        EffectGuard.ValidateFrame(frame, width, height, nameof(frame));

        if (doChroma)
        {
            byte[]? background = null;
            if (setIndex < VirtualSets.Names.Length)
            {
                background = VirtualSets.GetBackground(setIndex, width, height);
            }
            else if (setIndex == CustomSetIndex &&
                     !string.IsNullOrWhiteSpace(input.CustomBackgroundPath))
            {
                background = GetCustomBackgroundCached(
                    input.CustomBackgroundPath, width, height);
            }
            // Unknown index / missing custom path / failed load: skip chroma.

            if (background is not null)
            {
                ChromaKey.Composite(frame, background, width, height,
                    input.KeyColorB, input.KeyColorG, input.KeyColorR,
                    input.ChromaTolerance, input.ChromaSoftness);
            }
        }

        if (doGrade)
        {
            if (hasLut)
            {
                CubeLut? lut = GetLutCached(lutPath!);
                lut?.Apply(frame, width, height, intensity);
            }
            else
            {
                ColorLooks.Apply(frame, width, height, lookName!, intensity);
            }
        }
    }

    private static CubeLut? GetLutCached(string path)
    {
        if (LutCache.Count > 32)
            LutCache.Clear();
        var key = (path, VirtualSets.LastWriteTicks(path));
        return LutCache.GetOrAdd(key, static k =>
        {
            try
            {
                return new CacheEntry<CubeLut>(CubeLut.Load(k.Path));
            }
            catch
            {
                // Cached failure; retried only when the file changes.
                return new CacheEntry<CubeLut>(null);
            }
        }).Value;
    }

    private static byte[]? GetCustomBackgroundCached(string path, int width, int height)
    {
        if (CustomCache.Count > 32)
            CustomCache.Clear();
        var key = (path, VirtualSets.LastWriteTicks(path), width, height);
        return CustomCache.GetOrAdd(key, static k =>
        {
            try
            {
                return new CacheEntry<byte[]>(
                    VirtualSets.LoadCustomBackground(k.Path, k.Width, k.Height));
            }
            catch
            {
                // Skip chroma silently, without throwing per frame.
                return new CacheEntry<byte[]>(null);
            }
        }).Value;
    }
}
