using System;
using System.IO;
using System.Linq;
using System.Text;
using RocksmithToTabLib;
using RocksmithToolkitLib.XML;
using Xunit;

namespace RocksmithToTabLib.Tests
{
    public class ConverterBugTests
    {
        static ConverterBugTests()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        private static Song2014 CreateMinimalSong(
            string title = "Test Song",
            string arrangement = "Lead",
            byte capo = 0,
            float avgTempo = 120f)
        {
            return new Song2014
            {
                Title = title,
                ArtistName = "Test Artist",
                ArtistNameSort = "Test Artist",
                AlbumName = "Test Album",
                AlbumYear = "2024",
                Arrangement = arrangement,
                AverageTempo = avgTempo,
                Capo = capo,
                Offset = 0f,
                SongLength = 8.0f,
                Tuning = new TuningStrings { String0 = 0, String1 = 0, String2 = 0, String3 = 0, String4 = 0, String5 = 0 },
                ArrangementProperties = new SongArrangementProperties2014
                {
                    PathLead = arrangement.Equals("Lead", StringComparison.OrdinalIgnoreCase) ? 1 : 0,
                    PathRhythm = arrangement.Equals("Rhythm", StringComparison.OrdinalIgnoreCase) ? 1 : 0,
                    PathBass = arrangement.Equals("Bass", StringComparison.OrdinalIgnoreCase) ? 1 : 0
                },
                ChordTemplates = Array.Empty<SongChordTemplate2014>(),
                Sections = new[]
                {
                    new SongSection { Name = "intro", Number = 1, StartTime = 0.0f }
                },
                Phrases = new[]
                {
                    new SongPhrase { Name = "p0", MaxDifficulty = 0 }
                },
                PhraseIterations = new[]
                {
                    new SongPhraseIteration2014 { PhraseId = 0, Time = 0.0f }
                },
                Ebeats = new[]
                {
                    // Bar 0: 0.0 -> 2.0 (120 BPM, 4/4)
                    new SongEbeat { Time = 0.0f, Measure = 0 },
                    new SongEbeat { Time = 0.5f, Measure = -1 },
                    new SongEbeat { Time = 1.0f, Measure = -1 },
                    new SongEbeat { Time = 1.5f, Measure = -1 },
                    // Bar 1: 2.0 -> 4.0
                    new SongEbeat { Time = 2.0f, Measure = 1 },
                    new SongEbeat { Time = 2.5f, Measure = -1 },
                    new SongEbeat { Time = 3.0f, Measure = -1 },
                    new SongEbeat { Time = 3.5f, Measure = -1 },
                    // Sentinel end bar
                    new SongEbeat { Time = 4.0f, Measure = 2 }
                },
                Levels = new[]
                {
                    new SongLevel2014
                    {
                        Difficulty = 0,
                        Notes = Array.Empty<SongNote2014>(),
                        Chords = Array.Empty<SongChord2014>()
                    }
                }
            };
        }

        [Fact]
        public void BassTuning_UsesArrangementTypeNotSongTitle()
        {
            var song = CreateMinimalSong(title: "Master of Puppets", arrangement: "Bass");
            song.Levels[0].Notes = new[]
            {
                new SongNote2014 { Time = 0.0f, String = 0, Fret = 0, SlideTo = -1, SlideUnpitchTo = -1, LeftHand = -1, RightHand = -1 }
            };

            var track = Converter.ConvertArrangement(song, "bass");

            // Standard 4-string bass MIDI pitches are E1=28, A1=33, D2=38, G2=43
            Assert.Equal(Track.InstrumentType.Bass, track.Instrument);
            Assert.Equal(28, track.Tuning[0]);
            Assert.Equal(33, track.Tuning[1]);
            Assert.Equal(38, track.Tuning[2]);
            Assert.Equal(43, track.Tuning[3]);
        }

        [Fact]
        public void BassTuning_SongTitledBass_IsNotDoubleTransposedInGpx()
        {
            var song = CreateMinimalSong(title: "Bass", arrangement: "Bass");
            song.Levels[0].Notes = new[]
            {
                new SongNote2014 { Time = 0.0f, String = 0, Fret = 0, SlideTo = -1, SlideUnpitchTo = -1, LeftHand = -1, RightHand = -1 }
            };

            var track = Converter.ConvertArrangement(song, "bass");
            var score = new Score { Title = song.Title, Artist = song.ArtistName, Comments = new System.Collections.Generic.List<string>() };
            score.Tracks.Add(track);

            string tempFile = Path.Combine(Path.GetTempPath(), $"bass-test-{Guid.NewGuid():N}.gpif");
            try
            {
                var exporter = new GpxExporter();
                exporter.ExportGpif(score, tempFile);
                string xml = File.ReadAllText(tempFile);
                Assert.Contains("<Pitches>28 33 38 43</Pitches>", xml);
            }
            finally
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
        }

        [Fact]
        public void SplitImplicitSlides_SecondChordStartsAfterFirstChord()
        {
            var song = CreateMinimalSong();
            // Place a targeted slide in bar 1 (t = 2.0s) with no matching target note
            song.Levels[0].Notes = new[]
            {
                new SongNote2014
                {
                    Time = 2.0f,
                    String = 0,
                    Fret = 5,
                    Sustain = 1.0f,
                    SlideTo = 7,
                    SlideUnpitchTo = -1,
                    LeftHand = -1,
                    RightHand = -1
                }
            };

            var track = Converter.ConvertArrangement(song, "lead");
            var bar1 = track.Bars[1];

            Assert.True(bar1.Chords.Count >= 2, "Implicit slide should split into source and target chords.");
            Assert.Equal(5, bar1.Chords[0].Notes[0].Fret);
            Assert.Equal(7, bar1.Chords[1].Notes[0].Fret);
            Assert.True(
                bar1.Chords[1].Start > bar1.Chords[0].Start,
                $"Expected split target chord Start ({bar1.Chords[1].Start}) > source Start ({bar1.Chords[0].Start})");
        }

        [Fact]
        public void CapoChordTemplate_NeverProducesNegativeFretsOrInvalidGP5BaseFret()
        {
            var song = CreateMinimalSong(capo: 4);
            // Malformed/edge CDLC template where a pressed fret is <= capo (e.g., fret 2 with capo 4)
            song.ChordTemplates = new[]
            {
                new SongChordTemplate2014
                {
                    ChordName = "C",
                    Fret0 = -1, Fret1 = 2, Fret2 = 5, Fret3 = 0, Fret4 = 5, Fret5 = 0,
                    Finger0 = -1, Finger1 = 1, Finger2 = 2, Finger3 = -1, Finger4 = 3, Finger5 = -1
                }
            };
            song.Levels[0].Chords = new[]
            {
                new SongChord2014 { Time = 0.0f, ChordId = 0 }
            };

            var track = Converter.ConvertArrangement(song, "rhythm");
            var template = track.ChordTemplates[0];

            // Open/muted strings are 0 or -1; fretted strings must never be < -1 (e.g. -2)
            for (int s = 0; s < 6; s++)
            {
                Assert.True(template.Frets[s] >= -1, $"String {s} has invalid negative fret {template.Frets[s]}");
            }
        }

        [Fact]
        public void PsarcBrowser_ImplementsIDisposable()
        {
            Assert.True(typeof(IDisposable).IsAssignableFrom(typeof(PsarcBrowser)),
                "PsarcBrowser opens a FileStream and must implement IDisposable.");
        }
    }
}
