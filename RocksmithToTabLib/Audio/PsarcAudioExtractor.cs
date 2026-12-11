using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace RocksmithToTabLib.Audio
{
    /// <summary>
    /// Locates a song's Wwise audio stream (.wem) inside a Rocksmith 2014 .psarc archive
    /// via its SoundBank (.bnk) DIDX/HIRC metadata and converts it to Ogg Vorbis.
    /// </summary>
    public static class PsarcAudioExtractor
    {
        /// <summary>
        /// Parses a Wwise SoundBank (.bnk) stream and returns the primary streamed WEM file ID
        /// referenced by its DIDX (Media Index) or HIRC (Sound SFX/Voice) chunk, or null if not found.
        /// </summary>
        public static uint? ExtractWemFileIdFromBnk(byte[] bnkBytes)
        {
            if (bnkBytes == null || bnkBytes.Length < 12)
                return null;

            // Detect endianness from BKHD chunk size (PC/Mac = LE, consoles = BE)
            string firstMagic = Encoding.ASCII.GetString(bnkBytes, 0, 4);
            if (firstMagic != "BKHD")
                return null;

            uint leSize = ReadU32LE(bnkBytes, 4);
            uint beSize = ReadU32BE(bnkBytes, 4);
            bool littleEndian = leSize <= (uint)bnkBytes.Length && (beSize > (uint)bnkBytes.Length || leSize < beSize);

            int pos = 0;
            uint? hircFallback = null;
            while (pos + 8 <= bnkBytes.Length)
            {
                string fourCc = Encoding.ASCII.GetString(bnkBytes, pos, 4);
                uint chunkSize = littleEndian ? ReadU32LE(bnkBytes, pos + 4) : ReadU32BE(bnkBytes, pos + 4);
                int payloadStart = pos + 8;
                if (payloadStart + chunkSize > bnkBytes.Length)
                    break;

                // DIDX holds 12-byte entries: [uint32 fileId, uint32 offset, uint32 length]
                if (fourCc == "DIDX" && chunkSize >= 12)
                {
                    uint fileId = littleEndian ? ReadU32LE(bnkBytes, payloadStart) : ReadU32BE(bnkBytes, payloadStart);
                    if (fileId != 0)
                        return fileId;
                }
                else if (fourCc == "HIRC" && chunkSize >= 16 && hircFallback == null)
                {
                    hircFallback = TryExtractFileIdFromHirc(bnkBytes, payloadStart, (int)chunkSize, littleEndian);
                }

                pos = payloadStart + (int)chunkSize;
            }

            return hircFallback;
        }

        private static uint? TryExtractFileIdFromHirc(byte[] data, int payloadStart, int chunkSize, bool littleEndian)
        {
            if (chunkSize < 4)
                return null;

            uint objCount = littleEndian ? ReadU32LE(data, payloadStart) : ReadU32BE(data, payloadStart);
            int cur = payloadStart + 4;
            int end = payloadStart + chunkSize;

            for (uint i = 0; i < objCount && cur + 5 <= end; ++i)
            {
                byte objType = data[cur];
                uint objLen = littleEndian ? ReadU32LE(data, cur + 1) : ReadU32BE(data, cur + 1);
                int objPayload = cur + 5;
                if (objPayload + objLen > end)
                    break;

                // HIRC object type 2 = Sound SFX / Sound Voice.
                // Layout (Wwise v88 / RS2014):
                //   [0..3] soundId (uint32)
                //   [4..7] pluginId (uint32)
                //   [8..11] streamType (uint32: 0=embedded, 1=streamed, 2=prefetched)
                //   [12..15] sourceId / fileId (uint32)
                if (objType == 2 && objLen >= 16)
                {
                    uint fileId = littleEndian ? ReadU32LE(data, objPayload + 12) : ReadU32BE(data, objPayload + 12);
                    if (fileId != 0)
                        return fileId;
                }

                cur = objPayload + (int)objLen;
            }

            return null;
        }

        /// <summary>
        /// Extracts and converts the song's backing audio from an open PSARC archive.
        /// Returns null if no matching audio is present in the archive.
        /// </summary>
        public static BackingAudioTrack ExtractBackingAudio(
            IReadOnlyList<Entry> entries,
            string songIdentifier,
            double songOffsetSeconds,
            bool isSingleSongArchive)
        {
            if (entries == null || entries.Count == 0)
                return null;

            Entry wemEntry = FindWemEntry(entries, songIdentifier, isSingleSongArchive);
            if (wemEntry == null)
                return null;

            byte[] wemBytes;
            using (var s = wemEntry.Data.OpenStream())
            using (var ms = new MemoryStream())
            {
                s.CopyTo(ms);
                wemBytes = ms.ToArray();
            }

            byte[] oggBytes = WemToOggConverter.Convert(wemBytes);
            return new BackingAudioTrack
            {
                AudioData = oggBytes,
                FileExtension = ".ogg",
                SongOffsetSeconds = songOffsetSeconds
            };
        }

        public static Entry FindWemEntry(IReadOnlyList<Entry> entries, string songIdentifier, bool isSingleSongArchive)
        {
            // 1. Prefer exact song soundbank match: audio/{windows|mac}/song_<identifier>.bnk (excluding *_preview.bnk)
            var bnkEntries = entries
                .Where(e => e.Name != null
                    && e.Name.EndsWith(".bnk", StringComparison.OrdinalIgnoreCase)
                    && !e.Name.EndsWith("_preview.bnk", StringComparison.OrdinalIgnoreCase))
                .ToList();

            Entry matchedBnk = null;
            if (!string.IsNullOrEmpty(songIdentifier))
            {
                string targetSuffix = $"/song_{songIdentifier}.bnk";
                matchedBnk = bnkEntries.FirstOrDefault(e => e.Name.EndsWith(targetSuffix, StringComparison.OrdinalIgnoreCase));
            }
            if (matchedBnk == null && isSingleSongArchive && bnkEntries.Count == 1)
            {
                matchedBnk = bnkEntries[0];
            }

            if (matchedBnk != null)
            {
                using (var s = matchedBnk.Data.OpenStream())
                using (var ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    uint? fileId = ExtractWemFileIdFromBnk(ms.ToArray());
                    if (fileId.HasValue)
                    {
                        string wemSuffix = $"/{fileId.Value}.wem";
                        var match = entries.FirstOrDefault(e => e.Name != null
                            && e.Name.EndsWith(wemSuffix, StringComparison.OrdinalIgnoreCase));
                        if (match != null)
                            return match;
                    }
                }
            }

            // 2. Safe fallback ONLY for single-song archives (CDLC): pick the largest .wem (full track vs 30s preview)
            if (isSingleSongArchive)
            {
                return entries
                    .Where(e => e.Name != null && e.Name.EndsWith(".wem", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(e => e.Length)
                    .FirstOrDefault();
            }

            return null;
        }

        private static uint ReadU32LE(byte[] data, int offset) =>
            (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));

        private static uint ReadU32BE(byte[] data, int offset) =>
            (uint)((data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3]);
    }
}
