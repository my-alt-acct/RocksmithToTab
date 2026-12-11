namespace RocksmithToTabLib
{
    /// <summary>
    /// Audio payload and timing offset to embed as a Guitar Pro 8 backing track.
    /// </summary>
    public class BackingAudioTrack
    {
        public byte[] AudioData { get; set; }
        public string FileExtension { get; set; } = ".ogg";
        /// <summary>
        /// Rocksmith SongOffset in seconds (typically negative, e.g. -5.0).
        /// Audio timeline position for chart time t is: audioTime = t + SongOffsetSeconds.
        /// </summary>
        public double SongOffsetSeconds { get; set; }
    }
}
