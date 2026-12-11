using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;
using RocksmithToTabLib;
using RocksmithToolkitLib.XML;
using Xunit;

namespace RocksmithToTabLib.Tests
{
    public class Gp8ExporterTests
    {
        private static Score CreateSampleScore()
        {
            var song = new Song2014
            {
                Title = "GP8 Sample",
                ArtistName = "Test Band",
                ArtistNameSort = "Test Band",
                AlbumName = "Test LP",
                AlbumYear = "2026",
                Arrangement = "Lead",
                AverageTempo = 120f,
                Offset = -2.0f,
                SongLength = 10.0f,
                Tuning = new TuningStrings(),
                ArrangementProperties = new SongArrangementProperties2014 { PathLead = 1 },
                ChordTemplates = new[]
                {
                    new SongChordTemplate2014
                    {
                        ChordName = "E5",
                        Fret0 = 0, Fret1 = 2, Fret2 = 2, Fret3 = -1, Fret4 = -1, Fret5 = -1,
                        Finger0 = -1, Finger1 = 1, Finger2 = 2, Finger3 = -1, Finger4 = -1, Finger5 = -1
                    }
                },
                Sections = new[]
                {
                    new SongSection { Name = "intro", Number = 1, StartTime = 2.0f },
                    new SongSection { Name = "verse", Number = 1, StartTime = 4.0f }
                },
                Phrases = new[] { new SongPhrase { Name = "p0", MaxDifficulty = 0 } },
                PhraseIterations = new[] { new SongPhraseIteration2014 { PhraseId = 0, Time = 2.0f } },
                Ebeats = new[]
                {
                    new SongEbeat { Time = 2.0f, Measure = 0 },
                    new SongEbeat { Time = 2.5f, Measure = -1 },
                    new SongEbeat { Time = 3.0f, Measure = -1 },
                    new SongEbeat { Time = 3.5f, Measure = -1 },
                    new SongEbeat { Time = 4.0f, Measure = 1 },
                    new SongEbeat { Time = 4.5f, Measure = -1 },
                    new SongEbeat { Time = 5.0f, Measure = -1 },
                    new SongEbeat { Time = 5.5f, Measure = -1 },
                    new SongEbeat { Time = 6.0f, Measure = 2 }
                },
                Levels = new[]
                {
                    new SongLevel2014
                    {
                        Difficulty = 0,
                        Notes = new[]
                        {
                            new SongNote2014
                            {
                                Time = 4.0f, String = 2, Fret = 7, Sustain = 0.5f,
                                HammerOn = 0, Vibrato = 80, SlideTo = -1, SlideUnpitchTo = -1,
                                LeftHand = 1, RightHand = -1,
                                BendValues = new[]
                                {
                                    new BendValue { Time = 4.0f, Step = 0f },
                                    new BendValue { Time = 4.25f, Step = 1.0f },
                                    new BendValue { Time = 4.5f, Step = 1.0f }
                                }
                            }
                        },
                        Chords = new[]
                        {
                            new SongChord2014 { Time = 2.0f, ChordId = 0 }
                        }
                    }
                }
            };

            var track = Converter.ConvertArrangement(song, "lead");
            return new Score
            {
                Title = song.Title,
                Artist = song.ArtistName,
                Album = song.AlbumName,
                Year = song.AlbumYear,
                Comments = new List<string> { "Unit Test" },
                Tracks = new List<Track> { track }
            };
        }

        [Fact]
        public void ExportGp_WithoutAudio_ProducesValidGp8ZipContainerAndXml()
        {
            var score = CreateSampleScore();
            var exporter = new Gp8Exporter();

            using (var ms = new MemoryStream())
            {
                exporter.ExportGp(score, ms);
                ms.Position = 0;

                using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
                {
                    Assert.NotNull(zip.GetEntry("VERSION"));
                    Assert.NotNull(zip.GetEntry("Content/score.gpif"));
                    Assert.NotNull(zip.GetEntry("Content/BinaryStylesheet"));
                    Assert.NotNull(zip.GetEntry("Content/PartConfiguration"));
                    Assert.NotNull(zip.GetEntry("Content/LayoutConfiguration"));
                    Assert.Null(zip.GetEntry("Content/Assets/backing-track.ogg"));

                    using (var sr = new StreamReader(zip.GetEntry("VERSION").Open()))
                        Assert.Equal("7.0", sr.ReadToEnd());

                    var doc = XDocument.Load(zip.GetEntry("Content/score.gpif").Open());
                    var root = doc.Root;
                    Assert.Equal("GPIF", root.Name.LocalName);
                    Assert.Equal("GP8", root.Element("Encoding")?.Element("EncodingDescription")?.Value);
                    Assert.Equal("GP8 Sample", root.Element("Score")?.Element("Title")?.Value);
                    Assert.Equal(2, root.Element("MasterBars")?.Elements("MasterBar").Count());
                    Assert.Null(root.Element("BackingTrack"));
                    Assert.Null(root.Element("Assets"));

                    // Verify tuning & bend properties
                    var pitches = root.Descendants("Pitches").First().Value;
                    Assert.Equal("40 45 50 55 59 64", pitches);
                    Assert.Contains(root.Descendants("Property"), p => p.Attribute("name")?.Value == "Bended");
                }
            }
        }

        [Fact]
        public void ExportGp_WithBackingAudio_EmbedsAudioAndComputes44100HzSyncPoints()
        {
            var score = CreateSampleScore();
            var fakeOgg = new byte[] { (byte)'O', (byte)'g', (byte)'g', (byte)'S', 1, 2, 3, 4, 5, 6 };
            // Bar 0 starts at t=2.0s; with SongOffset=-1.5s, Bar 0 lands at +0.5s in the audio file,
            // and Bar 1 (t=4.0s) lands at +2.5s in the audio file (delta = +2.0s => 88200 frames).
            var audio = new BackingAudioTrack
            {
                AudioData = fakeOgg,
                FileExtension = ".ogg",
                SongOffsetSeconds = -1.5
            };

            var exporter = new Gp8Exporter();
            using (var ms = new MemoryStream())
            {
                exporter.ExportGp(score, ms, audio);
                ms.Position = 0;

                using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
                {
                    var audioEntry = zip.GetEntry("Content/Assets/backing-track.ogg");
                    Assert.NotNull(audioEntry);
                    using (var audioMs = new MemoryStream())
                    {
                        audioEntry.Open().CopyTo(audioMs);
                        Assert.Equal(fakeOgg, audioMs.ToArray());
                    }

                    var doc = XDocument.Load(zip.GetEntry("Content/score.gpif").Open());
                    var root = doc.Root;

                    var backingTrack = root.Element("BackingTrack");
                    Assert.NotNull(backingTrack);
                    Assert.Equal("0", backingTrack.Element("AssetId")?.Value);
                    // FramePadding = -0.5s * 44100 = -22050
                    Assert.Equal("-22050", backingTrack.Element("FramePadding")?.Value);

                    var embeddedPath = root.Element("Assets")?.Element("Asset")?.Element("EmbeddedFilePath")?.Value;
                    Assert.Equal("Content/Assets/backing-track.ogg", embeddedPath);

                    var syncPoints = root.Element("MasterTrack")
                        ?.Element("Automations")
                        ?.Elements("Automation")
                        .Where(a => a.Element("Type")?.Value == "SyncPoint")
                        .ToList();

                    Assert.NotNull(syncPoints);
                    Assert.Equal(2, syncPoints.Count);
                    Assert.Equal("0", syncPoints[0].Element("Value")?.Element("FrameOffset")?.Value);
                    Assert.Equal("88200", syncPoints[1].Element("Value")?.Element("FrameOffset")?.Value);
                    Assert.Equal("120", syncPoints[0].Element("Value")?.Element("ModifiedTempo")?.Value);
                }
            }
        }
    }
}
