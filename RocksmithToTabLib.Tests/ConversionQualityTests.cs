using System;
using System.Collections.Generic;
using System.Linq;
using RocksmithToTabLib;
using RocksmithToolkitLib.XML;
using Xunit;

namespace RocksmithToTabLib.Tests
{
    public class ConversionQualityTests
    {
        [Fact]
        public void RhythmDetector_HumanizedStraightEighths_ProducesNoStrayTriplets()
        {
            // 4/4 measure (192 ticks, beat=48). Eight straight eighth notes (ideal 24 each)
            // with realistic Rocksmith humanization jitter (~3-4 ticks off).
            var durations = new List<float> { 21.5f, 26.5f, 22.0f, 26.0f, 25.5f, 22.5f, 21.0f, 27.0f };
            var result = RhythmDetector.GetRhythm(durations, measureDuration: 192, beatDuration: 48);

            Assert.Equal(192, result.Sum(r => r.Duration));
            Assert.All(result, r => Assert.Equal(24, r.Duration));
        }

        [Fact]
        public void RhythmDetector_TrueTriplets_PreservesTripletSubdivision()
        {
            // Beat 1: 3 eighth-note triplets (~16 ticks each); beats 2-4: quarter notes (48 each)
            var durations = new List<float> { 15.8f, 16.3f, 15.9f, 48.0f, 48.0f, 48.0f };
            var result = RhythmDetector.GetRhythm(durations, measureDuration: 192, beatDuration: 48);

            Assert.Equal(192, result.Sum(r => r.Duration));
            Assert.Equal(new[] { 16, 16, 16, 48, 48, 48 }, result.Select(r => r.Duration).ToArray());
        }

        [Fact]
        public void RhythmDetector_HumanizedSixteenths_ProducesCleanSixteenths()
        {
            // 4 beats of 16th notes with ±1.8 tick humanization jitter
            var durations = new List<float>
            {
                10.5f, 13.5f, 11.0f, 13.0f,
                12.8f, 11.2f, 10.6f, 13.4f,
                11.5f, 12.5f, 13.2f, 10.8f,
                12.0f, 10.7f, 13.3f, 12.0f
            };
            var result = RhythmDetector.GetRhythm(durations, measureDuration: 192, beatDuration: 48);

            Assert.Equal(192, result.Sum(r => r.Duration));
            Assert.All(result, r => Assert.Equal(12, r.Duration));
        }

        [Fact]
        public void TempoSmoothing_EliminatesSmallPerBarJitter_PreservesRealChanges()
        {
            // Simulate 6 bars of 4/4:
            // Bars 0-3 hover around 120 BPM (bar lengths 2.00, 1.98, 2.03, 1.99 => 120, 121, 118, 121 BPM)
            // Bars 4-5 jump to 150 BPM (bar lengths 1.60, 1.59 => 150, 151 BPM)
            var ebeats = new List<SongEbeat>();
            float t = 0f;
            float[] barLengths = { 2.00f, 1.98f, 2.03f, 1.99f, 1.60f, 1.59f };
            for (int m = 0; m < barLengths.Length; m++)
            {
                float step = barLengths[m] / 4f;
                for (int b = 0; b < 4; b++)
                {
                    ebeats.Add(new SongEbeat { Time = t + b * step, Measure = b == 0 ? (short)m : (short)-1 });
                }
                t += barLengths[m];
            }
            ebeats.Add(new SongEbeat { Time = t, Measure = (short)barLengths.Length });

            var song = new Song2014
            {
                Title = "Tempo Test",
                ArtistName = "Artist",
                Arrangement = "Lead",
                AverageTempo = 120f,
                Tuning = new TuningStrings(),
                ArrangementProperties = new SongArrangementProperties2014 { PathLead = 1 },
                ChordTemplates = Array.Empty<SongChordTemplate2014>(),
                Sections = Array.Empty<SongSection>(),
                Phrases = new[] { new SongPhrase { Name = "p0", MaxDifficulty = 0 } },
                PhraseIterations = new[] { new SongPhraseIteration2014 { PhraseId = 0, Time = 0f } },
                Ebeats = ebeats.ToArray(),
                Levels = new[] { new SongLevel2014 { Difficulty = 0, Notes = Array.Empty<SongNote2014>(), Chords = Array.Empty<SongChord2014>() } }
            };

            var track = Converter.ConvertArrangement(song, "lead");

            // Bars 0-3 should have smoothed constant tempo (no 120->121->118->121 jitter)
            Assert.Equal(track.Bars[0].BeatsPerMinute, track.Bars[1].BeatsPerMinute);
            Assert.Equal(track.Bars[0].BeatsPerMinute, track.Bars[2].BeatsPerMinute);
            Assert.Equal(track.Bars[0].BeatsPerMinute, track.Bars[3].BeatsPerMinute);
            // Bar 4 should reflect the genuine tempo jump to ~150 BPM
            Assert.InRange(track.Bars[4].BeatsPerMinute, 148, 152);
            Assert.Equal(track.Bars[4].BeatsPerMinute, track.Bars[5].BeatsPerMinute);
        }

        [Fact]
        public void PreserveRests_DoesNotCarryUnsustainedNoteAcrossBarline()
        {
            var song = new Song2014
            {
                Title = "Rest Test",
                ArtistName = "Artist",
                Arrangement = "Lead",
                AverageTempo = 120f,
                Tuning = new TuningStrings(),
                ArrangementProperties = new SongArrangementProperties2014 { PathLead = 1 },
                ChordTemplates = Array.Empty<SongChordTemplate2014>(),
                Sections = Array.Empty<SongSection>(),
                Phrases = new[] { new SongPhrase { Name = "p0", MaxDifficulty = 0 } },
                PhraseIterations = new[] { new SongPhraseIteration2014 { PhraseId = 0, Time = 0f } },
                Ebeats = new[]
                {
                    new SongEbeat { Time = 0.0f, Measure = 0 },
                    new SongEbeat { Time = 0.5f, Measure = -1 },
                    new SongEbeat { Time = 1.0f, Measure = -1 },
                    new SongEbeat { Time = 1.5f, Measure = -1 },
                    new SongEbeat { Time = 2.0f, Measure = 1 },
                    new SongEbeat { Time = 2.5f, Measure = -1 },
                    new SongEbeat { Time = 3.0f, Measure = -1 },
                    new SongEbeat { Time = 3.5f, Measure = -1 },
                    new SongEbeat { Time = 4.0f, Measure = 2 }
                },
                Levels = new[]
                {
                    new SongLevel2014
                    {
                        Difficulty = 0,
                        Notes = new[]
                        {
                            // Short note at beat 1 of bar 0 (no sustain), then silence until beat 2 of bar 1
                            new SongNote2014 { Time = 0.0f, String = 0, Fret = 5, Sustain = 0.0f, SlideTo = -1, SlideUnpitchTo = -1, LeftHand = -1, RightHand = -1 },
                            new SongNote2014 { Time = 2.5f, String = 0, Fret = 7, Sustain = 0.0f, SlideTo = -1, SlideUnpitchTo = -1, LeftHand = -1, RightHand = -1 }
                        },
                        Chords = Array.Empty<SongChord2014>()
                    }
                }
            };

            var track = Converter.ConvertArrangement(song, "lead");

            // Bar 1 starts at 2.0s with no note until 2.5s; since bar 0's note had Sustain=0,
            // bar 1 beat 1 should be a rest (empty Notes), NOT an extended tie of fret 5.
            Assert.Empty(track.Bars[1].Chords[0].Notes);
        }

        [Fact]
        public void AnchorFingering_PopulatesLeftFingeringWhenMissing()
        {
            var song = new Song2014
            {
                Title = "Anchor Test",
                ArtistName = "Artist",
                Arrangement = "Lead",
                AverageTempo = 120f,
                Tuning = new TuningStrings(),
                ArrangementProperties = new SongArrangementProperties2014 { PathLead = 1 },
                ChordTemplates = Array.Empty<SongChordTemplate2014>(),
                Sections = Array.Empty<SongSection>(),
                Phrases = new[] { new SongPhrase { Name = "p0", MaxDifficulty = 0 } },
                PhraseIterations = new[] { new SongPhraseIteration2014 { PhraseId = 0, Time = 0f } },
                Ebeats = new[]
                {
                    new SongEbeat { Time = 0.0f, Measure = 0 },
                    new SongEbeat { Time = 0.5f, Measure = -1 },
                    new SongEbeat { Time = 1.0f, Measure = -1 },
                    new SongEbeat { Time = 1.5f, Measure = -1 },
                    new SongEbeat { Time = 2.0f, Measure = 1 }
                },
                Levels = new[]
                {
                    new SongLevel2014
                    {
                        Difficulty = 0,
                        Anchors = new[]
                        {
                            new SongAnchor2014 { Time = 0.0f, Fret = 5, Width = 4 }
                        },
                        Notes = new[]
                        {
                            new SongNote2014 { Time = 0.0f, String = 0, Fret = 5, SlideTo = -1, SlideUnpitchTo = -1, LeftHand = -1, RightHand = -1 },
                            new SongNote2014 { Time = 0.5f, String = 0, Fret = 6, SlideTo = -1, SlideUnpitchTo = -1, LeftHand = -1, RightHand = -1 },
                            new SongNote2014 { Time = 1.0f, String = 0, Fret = 7, SlideTo = -1, SlideUnpitchTo = -1, LeftHand = -1, RightHand = -1 },
                            new SongNote2014 { Time = 1.5f, String = 0, Fret = 8, SlideTo = -1, SlideUnpitchTo = -1, LeftHand = -1, RightHand = -1 }
                        },
                        Chords = Array.Empty<SongChord2014>()
                    }
                }
            };

            var track = Converter.ConvertArrangement(song, "lead");
            var fingerings = track.Bars[0].Chords.Select(c => c.Notes[0].LeftFingering).ToArray();
            Assert.Equal(new[] { 1, 2, 3, 4 }, fingerings);
        }
    }
}
