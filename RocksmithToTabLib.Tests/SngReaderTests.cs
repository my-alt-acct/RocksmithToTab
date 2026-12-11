using System;
using System.IO;
using MiscUtil.Conversion;
using MiscUtil.IO;
using RocksmithToolkitLib.Sng2014HSL;
using Xunit;

namespace RocksmithToTabLib.Tests
{
    public class SngReaderTests
    {
        [Fact]
        public void SngRead_WhenVocalsCountIsZero_SkipsSymbolsSectionsAndParsesArrangements()
        {
            // Build a minimal binary SNG stream matching Rocksmith 2014 instrument layout:
            // Vocals.Count == 0 => SymbolsHeader/SymbolsTexture/SymbolsDefinition are OMITTED,
            // followed immediately by PhraseIterations, PhraseExtraInfo, ..., Arrangements, Metadata.
            using (var ms = new MemoryStream())
            using (var w = new EndianBinaryWriter(EndianBitConverter.Little, ms))
            {
                w.Write(0); // BPMs.Count
                w.Write(0); // Phrases.Count
                w.Write(0); // Chords.Count
                w.Write(0); // ChordNotes.Count
                w.Write(0); // Vocals.Count == 0 (NO Symbols* sections follow!)

                // PhraseIterations: 1 entry (PhraseId=0, StartTime=1.5f, NextPhraseTime=5.0f, Difficulty[3]={0,0,0})
                w.Write(1);
                w.Write(0);
                w.Write(1.5f);
                w.Write(5.0f);
                w.Write(0); w.Write(0); w.Write(0);

                w.Write(0); // PhraseExtraInfo.Count
                w.Write(0); // NLD.Count
                w.Write(0); // Actions.Count
                w.Write(0); // Events.Count
                w.Write(0); // Tones.Count
                w.Write(0); // DNAs.Count
                w.Write(0); // Sections.Count

                // Arrangements: 1 empty difficulty level
                w.Write(1);
                w.Write(0); // Difficulty
                w.Write(0); // Anchors.Count
                w.Write(0); // AnchorExtensions.Count
                w.Write(0); // Fingerprints1.Count
                w.Write(0); // Fingerprints2.Count
                w.Write(0); // Notes.Count
                w.Write(0); // PhraseCount
                w.Write(0); // PhraseIterationCount1
                w.Write(0); // PhraseIterationCount2

                // Metadata
                w.Write(100000.0); // MaxScore
                w.Write(10.0);     // MaxNotesAndChords
                w.Write(10.0);     // MaxNotesAndChords_Real
                w.Write(1000.0);   // PointsPerNote
                w.Write(0.5f);     // FirstBeatLength
                w.Write(1.5f);     // StartTime
                w.Write((byte)0);  // CapoFretId
                w.Write(new byte[32]); // LastConversionDateTime
                w.Write((short)1); // Part
                w.Write(120.0f);   // SongLength
                w.Write(6);        // StringCount
                for (int s = 0; s < 6; s++) w.Write((short)0); // Tuning[6]
                w.Write(1.5f);     // Unk11
                w.Write(1.5f);     // Unk12
                w.Write(0);        // MaxDifficulty

                ms.Position = 0;
                var reader = new EndianBinaryReader(EndianBitConverter.Little, ms);
                var sng = new Sng();
                sng.read(reader);

                Assert.Equal(0, sng.Vocals.Count);
                Assert.Equal(1, sng.PhraseIterations.Count);
                Assert.Equal(1.5f, sng.PhraseIterations.PhraseIterations[0].StartTime);
                Assert.Equal(1, sng.Arrangements.Count);
                Assert.Equal(120.0f, sng.Metadata.SongLength);
                Assert.Equal(6, sng.Metadata.StringCount);
                Assert.Equal(ms.Length, ms.Position);
            }
        }
    }
}
