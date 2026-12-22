namespace Hubertech.Pulse.Api.Infrastructure.Rf;

public static class V3TunerModes
{
    public const string OutOfRange = "OutOfRange";
    public const string DirectSampling = "DirectSampling";
    public const string Quadrature = "Quadrature";
}

public sealed record V3CheckResult(
    long FrequencyHz,
    bool Supported,
    string Mode,
    string ModeLabel,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Notes);

/// <summary>
/// Deterministic hardware check against the published RTL-SDR Blog V3 specifications:
/// Q-branch direct sampling from 500 kHz to 24 MHz, the R820T2/R860 quadrature tuner from just above 24 MHz to 1766 MHz.
/// </summary>
public static class RtlSdrV3Analyzer
{
    public const long MinHz = 500_000;
    public const long DirectSamplingMaxHz = 24_000_000;
    public const long MaxHz = 1_766_000_000;
    public const long NyquistHz = 14_400_000;          // 28.8 MSPS ADC clock / 2
    public const long DirectSamplingClockHz = 28_800_000;
    public const long NyquistWarningMarginHz = 1_000_000;
    public const long HydrogenLineHz = 1_420_405_751;
    public const long HydrogenLineMarginHz = 5_000_000;

    public static V3CheckResult Analyze(long frequencyHz)
    {
        var warnings = new List<string>();
        var notes = new List<string>();

        if (frequencyHz < MinHz || frequencyHz > MaxHz)
        {
            warnings.Add(frequencyHz < MinHz
                ? "Below 500 kHz: outside the V3's native range, even in direct sampling. Use an upconverter."
                : "Above 1,766 MHz: beyond the R820T2/R860 tuner's upper limit. Use a downconverter or different hardware.");
            return new V3CheckResult(frequencyHz, false, V3TunerModes.OutOfRange, "Out of range", warnings, notes);
        }

        if (frequencyHz <= DirectSamplingMaxHz)
        {
            notes.Add("Enable Q-branch direct sampling (direct_samp=2) and connect an HF antenna, such as a long wire.");
            notes.Add("The built-in 25 MHz low-pass filter limits out-of-band signals.");
            warnings.Add("No hardware gain control in direct sampling mode: manage levels with attenuation or software gain.");
            if (frequencyHz >= NyquistHz - NyquistWarningMarginHz)
            {
                var image = DirectSamplingClockHz - frequencyHz;
                warnings.Add($"Near or above the 14.4 MHz Nyquist frequency: signals mirror around 14.4 MHz " +
                             $"(this frequency also shows up at {image / 1e6:0.###} MHz). Strong out-of-band signals may alias in.");
            }
            return new V3CheckResult(frequencyHz, true, V3TunerModes.DirectSampling, "Q-branch direct sampling", warnings, notes);
        }

        notes.Add("Tuned by the R820T2/R860 tuner; no direct sampling needed.");
        notes.Add("2.4 MSPS is the maximum stable continuous sample rate (about 4.8 MB/s over USB).");
        notes.Add("1 PPM TCXO: little frequency correction is needed.");
        if (Math.Abs(frequencyHz - HydrogenLineHz) <= HydrogenLineMarginHz)
        {
            warnings.Add("Hydrogen line (1420.405751 MHz): needs an external dish or horn plus an LNA powered by the V3's 4.5 V bias-tee (180 mA max).");
        }
        return new V3CheckResult(frequencyHz, true, V3TunerModes.Quadrature, "Quadrature tuner mode", warnings, notes);
    }
}
