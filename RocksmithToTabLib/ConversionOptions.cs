namespace RocksmithToTabLib
{
    /// <summary>
    /// Configurable options controlling rhythmic quantization, tempo smoothing,
    /// sustain/rest preservation, and fingering inference during conversion.
    /// </summary>
    public class ConversionOptions
    {
        public static ConversionOptions Default => new ConversionOptions();

        /// <summary>
        /// Smooth small per-bar BPM fluctuations (e.g., ±1-3 BPM live audio drift)
        /// while keeping exact Bar.Start/Bar.End timestamps for audio sync.
        /// </summary>
        public bool SmoothTempo { get; set; } = true;

        /// <summary>
        /// Minimum BPM deviation required to emit a tempo change when SmoothTempo is enabled.
        /// </summary>
        public int TempoChangeThresholdBpm { get; set; } = 4;

        /// <summary>
        /// When true, do not stretch unsustained notes across barlines and insert rests
        /// when explicit sustain ends with a significant gap before the next note.
        /// </summary>
        public bool PreserveRests { get; set; } = true;

        /// <summary>
        /// Minimum gap (in beats) after an explicit note sustain ends before inserting a rest.
        /// </summary>
        public float MinRestGapBeats { get; set; } = 0.5f;

        /// <summary>
        /// Infer missing left-hand fingerings from Rocksmith hand-position Anchors.
        /// </summary>
        public bool InferFingeringFromAnchors { get; set; } = true;
    }
}
