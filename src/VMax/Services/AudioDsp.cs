namespace VMax.Services;

/// <summary>
/// A single second-order IIR (biquad) filter using the RBJ Audio EQ Cookbook
/// coefficients and a Direct Form I structure with double-precision state.
/// A freshly constructed filter is an identity (pass-through) filter until one
/// of the <c>Set*</c> methods is called. Not thread-safe: coefficient updates
/// are expected to be infrequent (UI thread) relative to <see cref="Process"/>.
/// </summary>
public sealed class BiquadFilter
{
    // Normalized coefficients (a0 == 1).
    private double _b0 = 1.0;
    private double _b1;
    private double _b2;
    private double _a1;
    private double _a2;

    // Direct Form I delay state.
    private double _x1;
    private double _x2;
    private double _y1;
    private double _y2;

    /// <summary>Configures the filter as a peaking (bell) EQ band.</summary>
    /// <param name="frequencyHz">Center frequency in hertz.</param>
    /// <param name="q">Quality factor; higher values give a narrower bell.</param>
    /// <param name="gainDb">Boost (positive) or cut (negative) at the center, in decibels.</param>
    /// <param name="sampleRate">Sample rate in hertz.</param>
    public void SetPeaking(double frequencyHz, double q, double gainDb, int sampleRate = 48000)
    {
        ComputeCommon(frequencyHz, q, gainDb, sampleRate,
            out double a, out double cosW0, out double alpha);

        double b0 = 1.0 + alpha * a;
        double b1 = -2.0 * cosW0;
        double b2 = 1.0 - alpha * a;
        double a0 = 1.0 + alpha / a;
        double a1 = -2.0 * cosW0;
        double a2 = 1.0 - alpha / a;

        SetCoefficients(b0, b1, b2, a0, a1, a2);
    }

    /// <summary>Configures the filter as a low-shelf EQ band.</summary>
    /// <param name="frequencyHz">Shelf corner frequency in hertz.</param>
    /// <param name="q">Quality factor controlling the shelf transition steepness.</param>
    /// <param name="gainDb">Boost (positive) or cut (negative) below the corner, in decibels.</param>
    /// <param name="sampleRate">Sample rate in hertz.</param>
    public void SetLowShelf(double frequencyHz, double q, double gainDb, int sampleRate = 48000)
    {
        ComputeCommon(frequencyHz, q, gainDb, sampleRate,
            out double a, out double cosW0, out double alpha);

        double twoSqrtAAlpha = 2.0 * Math.Sqrt(a) * alpha;
        double b0 = a * ((a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha);
        double b1 = 2.0 * a * ((a - 1.0) - (a + 1.0) * cosW0);
        double b2 = a * ((a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha);
        double a0 = (a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha;
        double a1 = -2.0 * ((a - 1.0) + (a + 1.0) * cosW0);
        double a2 = (a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha;

        SetCoefficients(b0, b1, b2, a0, a1, a2);
    }

    /// <summary>Configures the filter as a high-shelf EQ band.</summary>
    /// <param name="frequencyHz">Shelf corner frequency in hertz.</param>
    /// <param name="q">Quality factor controlling the shelf transition steepness.</param>
    /// <param name="gainDb">Boost (positive) or cut (negative) above the corner, in decibels.</param>
    /// <param name="sampleRate">Sample rate in hertz.</param>
    public void SetHighShelf(double frequencyHz, double q, double gainDb, int sampleRate = 48000)
    {
        ComputeCommon(frequencyHz, q, gainDb, sampleRate,
            out double a, out double cosW0, out double alpha);

        double twoSqrtAAlpha = 2.0 * Math.Sqrt(a) * alpha;
        double b0 = a * ((a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha);
        double b1 = -2.0 * a * ((a - 1.0) + (a + 1.0) * cosW0);
        double b2 = a * ((a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha);
        double a0 = (a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha;
        double a1 = 2.0 * ((a - 1.0) - (a + 1.0) * cosW0);
        double a2 = (a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha;

        SetCoefficients(b0, b1, b2, a0, a1, a2);
    }

    /// <summary>
    /// Processes one sample. Non-finite input is treated as silence; if the
    /// filter state ever becomes non-finite it is reset and silence is returned.
    /// </summary>
    /// <param name="sample">Input sample, nominally in the range -1..1.</param>
    /// <returns>The filtered sample.</returns>
    public float Process(float sample)
    {
        double x = float.IsFinite(sample) ? sample : 0.0;

        double y = _b0 * x + _b1 * _x1 + _b2 * _x2
                 - _a1 * _y1 - _a2 * _y2;

        if (!double.IsFinite(y))
        {
            Reset();
            return 0f;
        }

        // Flush denormals / inaudible tails to zero to avoid CPU spikes and
        // endless ringing at vanishing amplitudes.
        if (Math.Abs(y) < 1e-18)
            y = 0.0;

        _x2 = _x1;
        _x1 = Math.Abs(x) < 1e-18 ? 0.0 : x;
        _y2 = _y1;
        _y1 = y;

        return (float)y;
    }

    /// <summary>Clears the filter delay state (coefficients are kept).</summary>
    public void Reset()
    {
        _x1 = 0.0;
        _x2 = 0.0;
        _y1 = 0.0;
        _y2 = 0.0;
    }

    /// <summary>Shared RBJ terms: A, cos(w0) and alpha, with sanitized inputs.</summary>
    private static void ComputeCommon(
        double frequencyHz, double q, double gainDb, int sampleRate,
        out double a, out double cosW0, out double alpha)
    {
        int fs = sampleRate > 0 ? sampleRate : 48000;

        double f = double.IsFinite(frequencyHz) ? frequencyHz : 1000.0;
        f = Math.Clamp(f, 10.0, fs * 0.49);

        double safeQ = double.IsFinite(q) ? q : 0.7071;
        safeQ = Math.Clamp(safeQ, 0.1, 18.0);

        double safeGain = double.IsFinite(gainDb) ? gainDb : 0.0;
        safeGain = Math.Clamp(safeGain, -30.0, 30.0);

        a = Math.Pow(10.0, safeGain / 40.0);
        double w0 = 2.0 * Math.PI * f / fs;
        cosW0 = Math.Cos(w0);
        alpha = Math.Sin(w0) / (2.0 * safeQ);
    }

    private void SetCoefficients(double b0, double b1, double b2, double a0, double a1, double a2)
    {
        if (!double.IsFinite(a0) || Math.Abs(a0) < 1e-12)
        {
            // Degenerate coefficients: fall back to pass-through.
            _b0 = 1.0;
            _b1 = 0.0;
            _b2 = 0.0;
            _a1 = 0.0;
            _a2 = 0.0;
            return;
        }

        double invA0 = 1.0 / a0;
        _b0 = b0 * invA0;
        _b1 = b1 * invA0;
        _b2 = b2 * invA0;
        _a1 = a1 * invA0;
        _a2 = a2 * invA0;
    }
}

/// <summary>
/// A 15-band graphic equalizer (25 Hz – 16 kHz, roughly 2/3-octave spacing)
/// for interleaved stereo audio at 48 kHz. Band 0 is a low shelf, band 14 a
/// high shelf, and the bands in between are peaking filters (Q ≈ 1.1).
/// Left and right channels have independent filter state. Processing is
/// allocation-free.
/// </summary>
public sealed class EqChain
{
    /// <summary>Center/corner frequency of each of the 15 bands, in hertz.</summary>
    public static readonly double[] Frequencies =
    {
        25, 40, 63, 100, 160, 250, 400, 630,
        1000, 1600, 2500, 4000, 6300, 10000, 16000,
    };

    private const int BandCount = 15;
    private const int SampleRate = 48000;
    private const double PeakingQ = 1.1;
    private const double ShelfQ = 0.7071;
    private const float GainEpsilonDb = 0.01f;

    private static readonly string[] PresetNameList =
    {
        "Flat", "Voice Clarity", "Broadcast", "Music",
        "Bass Boost", "Treble Boost", "Telephone",
    };

    // One filter per band per channel, plus the gains last pushed into them
    // (so direct writes to GainsDb are picked up on the next ProcessStereo).
    private readonly BiquadFilter[] _left = new BiquadFilter[BandCount];
    private readonly BiquadFilter[] _right = new BiquadFilter[BandCount];
    private readonly float[] _appliedGainsDb = new float[BandCount];
    private bool _anyNonZeroGain;

    /// <summary>Creates a flat (all gains 0 dB), enabled equalizer.</summary>
    public EqChain()
    {
        GainsDb = new float[BandCount];
        for (int band = 0; band < BandCount; band++)
        {
            _left[band] = new BiquadFilter();
            _right[band] = new BiquadFilter();
            UpdateBand(band, 0f);
        }
    }

    /// <summary>When false, <see cref="ProcessStereo"/> leaves audio untouched.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Per-band gain in decibels (length 15, default all 0). Prefer
    /// <see cref="SetGain"/>/<see cref="SetAllGains"/>; values written directly
    /// into this array are detected and applied on the next processed block.
    /// </summary>
    public float[] GainsDb { get; }

    /// <summary>Names of the built-in presets accepted by <see cref="ApplyPreset"/>.</summary>
    public static string[] PresetNames => (string[])PresetNameList.Clone();

    /// <summary>Sets one band's gain, clamped to -15..+15 dB.</summary>
    /// <param name="band">Band index, 0 (25 Hz) through 14 (16 kHz); out-of-range indices are ignored.</param>
    /// <param name="gainDb">Gain in decibels.</param>
    public void SetGain(int band, double gainDb)
    {
        if ((uint)band >= BandCount)
            return;

        float clamped = ClampGain(gainDb);
        GainsDb[band] = clamped;
        UpdateBand(band, clamped);
        RefreshAnyNonZeroGain();
    }

    /// <summary>
    /// Sets band gains from a list, each clamped to -15..+15 dB. Only the
    /// first 15 entries are used; bands beyond the list length keep their
    /// current gain.
    /// </summary>
    /// <param name="gainsDb">Gains in decibels, in band order.</param>
    public void SetAllGains(IReadOnlyList<double> gainsDb)
    {
        if (gainsDb is null)
            return;

        int count = Math.Min(BandCount, gainsDb.Count);
        for (int band = 0; band < count; band++)
        {
            float clamped = ClampGain(gainsDb[band]);
            GainsDb[band] = clamped;
            UpdateBand(band, clamped);
        }

        RefreshAnyNonZeroGain();
    }

    /// <summary>
    /// Applies a named preset (case-insensitive; see <see cref="PresetNames"/>).
    /// Unknown names leave the current gains unchanged.
    /// </summary>
    /// <param name="name">Preset name.</param>
    public void ApplyPreset(string name)
    {
        double[]? preset = name?.Trim().ToLowerInvariant() switch
        {
            "flat" => new double[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 },
            // Cut rumble and low-mid mud, lift presence/intelligibility.
            "voice clarity" => new double[] { -6, -5, -4, -2, -1, -2, -1, 0, 1, 2, 3, 3, 2, 1, 0 },
            // Polished on-air sound: a little weight, dipped mud, presence + air.
            "broadcast" => new double[] { 1.5, 1.5, 1, 0, -1, -2, -1, 0, 1, 2, 3, 3, 2, 2, 2 },
            // Gentle "smile" curve.
            "music" => new double[] { 3, 3, 2, 1, 0, -1, -1, 0, 0, 1, 1, 2, 2, 3, 3 },
            "bass boost" => new double[] { 8, 7, 6, 4, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 },
            "treble boost" => new double[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 2, 4, 6, 7, 8 },
            // Narrow ~400 Hz – 2.5 kHz band-pass character.
            "telephone" => new double[] { -15, -15, -15, -12, -8, -2, 2, 3, 3, 2, 0, -6, -12, -15, -15 },
            _ => null,
        };

        if (preset is not null)
            SetAllGains(preset);
    }

    /// <summary>
    /// Processes interleaved stereo audio in place. No-op when disabled or
    /// when every band gain is (near) 0 dB.
    /// </summary>
    /// <param name="buffer">Interleaved left/right samples.</param>
    /// <param name="frames">Number of stereo frames to process from the start of <paramref name="buffer"/>.</param>
    public void ProcessStereo(float[] buffer, int frames)
    {
        if (!Enabled || buffer is null || frames <= 0)
            return;

        SyncDirectGainWrites();
        if (!_anyNonZeroGain)
            return;

        int frameCount = Math.Min(frames, buffer.Length / 2);
        for (int frame = 0; frame < frameCount; frame++)
        {
            int i = frame * 2;
            float left = buffer[i];
            float right = buffer[i + 1];

            for (int band = 0; band < BandCount; band++)
            {
                left = _left[band].Process(left);
                right = _right[band].Process(right);
            }

            buffer[i] = left;
            buffer[i + 1] = right;
        }
    }

    private static float ClampGain(double gainDb)
    {
        if (!double.IsFinite(gainDb))
            return 0f;
        return (float)Math.Clamp(gainDb, -15.0, 15.0);
    }

    private void UpdateBand(int band, float gainDb)
    {
        double frequency = Frequencies[band];
        if (band == 0)
        {
            _left[band].SetLowShelf(frequency, ShelfQ, gainDb, SampleRate);
            _right[band].SetLowShelf(frequency, ShelfQ, gainDb, SampleRate);
        }
        else if (band == BandCount - 1)
        {
            _left[band].SetHighShelf(frequency, ShelfQ, gainDb, SampleRate);
            _right[band].SetHighShelf(frequency, ShelfQ, gainDb, SampleRate);
        }
        else
        {
            _left[band].SetPeaking(frequency, PeakingQ, gainDb, SampleRate);
            _right[band].SetPeaking(frequency, PeakingQ, gainDb, SampleRate);
        }

        _appliedGainsDb[band] = gainDb;
    }

    /// <summary>Picks up gains written directly into <see cref="GainsDb"/>.</summary>
    private void SyncDirectGainWrites()
    {
        for (int band = 0; band < BandCount; band++)
        {
            float clamped = ClampGain(GainsDb[band]);
            if (Math.Abs(clamped - _appliedGainsDb[band]) > 1e-6f)
            {
                GainsDb[band] = clamped;
                UpdateBand(band, clamped);
            }
        }

        RefreshAnyNonZeroGain();
    }

    private void RefreshAnyNonZeroGain()
    {
        _anyNonZeroGain = false;
        for (int band = 0; band < BandCount; band++)
        {
            if (Math.Abs(_appliedGainsDb[band]) >= GainEpsilonDb)
            {
                _anyNonZeroGain = true;
                return;
            }
        }
    }
}

/// <summary>
/// A feed-forward, stereo-linked peak compressor for interleaved stereo audio
/// at 48 kHz, with a soft-knee static curve, attack/release gain smoothing
/// and makeup gain. The louder channel drives gain reduction for both
/// channels, preserving the stereo image. Processing is allocation-free.
/// Disabled by default.
/// </summary>
public sealed class Compressor
{
    private const int SampleRate = 48000;
    private const double KneeDb = 6.0;
    private static readonly double DbToNaturalLog = Math.Log(10.0) / 20.0; // ln(10)/20

    // Smoothed gain reduction in dB (always <= 0).
    private double _gainReductionDb;

    /// <summary>
    /// When false, <see cref="ProcessStereo"/> leaves audio untouched and
    /// <see cref="GainReductionDb"/> decays back toward 0.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>Level above which compression begins, in dBFS.</summary>
    public double ThresholdDb { get; set; } = -18;

    /// <summary>Compression ratio (e.g. 3 means 3:1); values below 1 act as 1:1.</summary>
    public double Ratio { get; set; } = 3;

    /// <summary>How quickly gain reduction engages, in milliseconds.</summary>
    public double AttackMs { get; set; } = 10;

    /// <summary>How quickly gain reduction recovers, in milliseconds.</summary>
    public double ReleaseMs { get; set; } = 150;

    /// <summary>Output makeup gain in decibels, applied after compression.</summary>
    public double MakeupDb { get; set; }

    /// <summary>
    /// Current smoothed gain reduction in decibels (always &lt;= 0), updated
    /// per processed block; suitable for driving a UI meter.
    /// </summary>
    public float GainReductionDb { get; private set; }

    /// <summary>
    /// Processes interleaved stereo audio in place. No-op (apart from decaying
    /// <see cref="GainReductionDb"/> toward 0) when disabled.
    /// </summary>
    /// <param name="buffer">Interleaved left/right samples.</param>
    /// <param name="frames">Number of stereo frames to process from the start of <paramref name="buffer"/>.</param>
    public void ProcessStereo(float[] buffer, int frames)
    {
        if (!Enabled)
        {
            DecayGainReduction(frames);
            return;
        }

        if (buffer is null || frames <= 0)
            return;

        // Sanitize parameters once per block (properties themselves are untouched).
        double thresholdDb = ClampFinite(ThresholdDb, -18.0, -60.0, 0.0);
        double ratio = ClampFinite(Ratio, 3.0, 1.0, 20.0);
        double attackMs = ClampFinite(AttackMs, 10.0, 0.1, 1000.0);
        double releaseMs = ClampFinite(ReleaseMs, 150.0, 10.0, 2000.0);
        double makeupDb = ClampFinite(MakeupDb, 0.0, -24.0, 24.0);

        double attackCoeff = Math.Exp(-1.0 / (attackMs * 0.001 * SampleRate));
        double releaseCoeff = Math.Exp(-1.0 / (releaseMs * 0.001 * SampleRate));
        double slope = 1.0 - 1.0 / ratio; // fraction of overshoot removed
        double makeupLinear = Math.Exp(makeupDb * DbToNaturalLog);

        // Peaks at/below this level need no log10: they are under the knee.
        double kneeFloorLinear = Math.Exp((thresholdDb - KneeDb / 2.0) * DbToNaturalLog);

        int frameCount = Math.Min(frames, buffer.Length / 2);
        double grDb = _gainReductionDb;

        for (int frame = 0; frame < frameCount; frame++)
        {
            int i = frame * 2;
            float left = buffer[i];
            float right = buffer[i + 1];
            if (!float.IsFinite(left)) left = 0f;
            if (!float.IsFinite(right)) right = 0f;

            // Stereo-linked peak detector.
            double peak = Math.Max(Math.Abs((double)left), Math.Abs((double)right));

            double targetGrDb = 0.0;
            if (peak > kneeFloorLinear && slope > 0.0)
            {
                double peakDb = 20.0 * Math.Log10(peak);
                double overDb = peakDb - thresholdDb;
                if (overDb >= KneeDb / 2.0)
                {
                    targetGrDb = -slope * overDb;
                }
                else if (overDb > -KneeDb / 2.0)
                {
                    // Soft knee: quadratic blend into the static curve.
                    double kneeInput = overDb + KneeDb / 2.0;
                    targetGrDb = -slope * kneeInput * kneeInput / (2.0 * KneeDb);
                }
            }

            // Branching gain smoothing: attack when reduction deepens,
            // release when it recovers.
            double coeff = targetGrDb < grDb ? attackCoeff : releaseCoeff;
            grDb = coeff * grDb + (1.0 - coeff) * targetGrDb;
            if (!double.IsFinite(grDb))
                grDb = 0.0;
            else if (grDb > 0.0)
                grDb = 0.0;
            else if (grDb > -1e-4 && targetGrDb == 0.0)
                grDb = 0.0; // flush inaudible tail

            double gain = makeupLinear * Math.Exp(grDb * DbToNaturalLog);
            buffer[i] = (float)(left * gain);
            buffer[i + 1] = (float)(right * gain);
        }

        _gainReductionDb = grDb;
        GainReductionDb = (float)Math.Min(0.0, grDb);
    }

    private void DecayGainReduction(int frames)
    {
        if (frames <= 0)
            return;

        // ~100 ms decay time constant, scaled by the block length so the
        // meter falls at the same rate regardless of block size.
        double coeff = Math.Exp(-frames / (0.100 * SampleRate));
        _gainReductionDb *= coeff;
        if (_gainReductionDb > -1e-4)
            _gainReductionDb = 0.0;
        GainReductionDb = (float)Math.Min(0.0, _gainReductionDb);
    }

    private static double ClampFinite(double value, double fallback, double min, double max)
        => double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}

/// <summary>
/// Per-channel DSP chain: a 15-band <see cref="EqChain"/> followed by a
/// <see cref="Compressor"/>, processing interleaved stereo audio in place.
/// </summary>
public sealed class ChannelDsp
{
    /// <summary>The channel's graphic equalizer (enabled, flat by default).</summary>
    public EqChain Eq { get; } = new();

    /// <summary>The channel's compressor (disabled by default).</summary>
    public Compressor Compressor { get; } = new();

    /// <summary>When false, <see cref="ProcessStereo"/> leaves audio untouched.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Processes interleaved stereo audio in place: EQ first, then compression.
    /// No-op when <see cref="Enabled"/> is false.
    /// </summary>
    /// <param name="buffer">Interleaved left/right samples.</param>
    /// <param name="frames">Number of stereo frames to process from the start of <paramref name="buffer"/>.</param>
    public void ProcessStereo(float[] buffer, int frames)
    {
        if (!Enabled)
            return;

        Eq.ProcessStereo(buffer, frames);
        Compressor.ProcessStereo(buffer, frames);
    }
}
