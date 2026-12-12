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
                    Assert.NotNull(zip.GetEntry("meta.json"));
                    Assert.NotNull(zip.GetEntry("Content/"));
                    Assert.NotNull(zip.GetEntry("Content/score.gpif"));
                    Assert.NotNull(zip.GetEntry("Content/BinaryStylesheet"));
                    Assert.NotNull(zip.GetEntry("Content/PartConfiguration"));
                    Assert.NotNull(zip.GetEntry("Content/LayoutConfiguration"));
                    Assert.NotNull(zip.GetEntry("Content/Preferences.json"));
                    Assert.DoesNotContain(zip.Entries, e => e.FullName.StartsWith("Content/Assets/", StringComparison.Ordinal));

                    using (var sr = new StreamReader(zip.GetEntry("VERSION").Open()))
                        Assert.Equal("7.0", sr.ReadToEnd());
                    using (var sr = new StreamReader(zip.GetEntry("meta.json").Open()))
                        Assert.Contains("\"hasAudio\": false", sr.ReadToEnd());
                    using (var sr = new StreamReader(zip.GetEntry("Content/Preferences.json").Open()))
                        Assert.Contains("\"backingTrackVisible\":false", sr.ReadToEnd());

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
            string expectedUuid = Gp8Exporter.ComputeAssetSha1Uuid(fakeOgg);
            string expectedAssetPath = $"Content/Assets/{expectedUuid}.ogg";

            // In Rocksmith 2014, bar.Start (from ebeats) is already absolute audio time from t=0
            // (including leading silence), while SongOffset = -bar[0].Start.
            // Bar 0 starts at t=2.0s => FramePadding = -2.0 * 44100 = -88200.
            // Both bars are exact 120 BPM (2.0s each), so error-bounded pruning collapses Bar 1 downbeat
            // and emits two anchors: (Bar 0, Pos 0, FrameOffset 0) and (Bar 1, Pos 1, FrameOffset 176400).
            var audio = new BackingAudioTrack
            {
                AudioData = fakeOgg,
                FileExtension = ".ogg",
                SongOffsetSeconds = -2.0
            };

            var exporter = new Gp8Exporter();
            using (var ms = new MemoryStream())
            {
                exporter.ExportGp(score, ms, audio);
                ms.Position = 0;

                using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
                {
                    Assert.NotNull(zip.GetEntry("Content/"));
                    Assert.NotNull(zip.GetEntry("Content/Assets/"));
                    Assert.NotNull(zip.GetEntry("meta.json"));
                    Assert.NotNull(zip.GetEntry("Content/Preferences.json"));

                    using (var sr = new StreamReader(zip.GetEntry("meta.json").Open()))
                        Assert.Contains("\"hasAudio\": true", sr.ReadToEnd());
                    using (var sr = new StreamReader(zip.GetEntry("Content/Preferences.json").Open()))
                        Assert.Contains("\"backingTrackVisible\":true", sr.ReadToEnd());

                    var audioEntry = zip.GetEntry(expectedAssetPath);
                    Assert.NotNull(audioEntry);
                    using (var audioMs = new MemoryStream())
                    {
                        audioEntry.Open().CopyTo(audioMs);
                        Assert.Equal(fakeOgg, audioMs.ToArray());
                    }

                    string rawXml;
                    using (var sr = new StreamReader(zip.GetEntry("Content/score.gpif").Open()))
                        rawXml = sr.ReadToEnd();
                    Assert.Contains($"<![CDATA[{expectedAssetPath}]]>", rawXml);
                    Assert.Contains($"<![CDATA[{expectedUuid}]]>", rawXml);
                    Assert.Contains("<![CDATA[Audio Track]]>", rawXml);

                    var doc = XDocument.Parse(rawXml);
                    var root = doc.Root;

                    var backingTrack = root.Element("BackingTrack");
                    Assert.NotNull(backingTrack);
                    Assert.Equal("0", backingTrack.Element("AssetId")?.Value);
                    Assert.Equal("6", backingTrack.Element("Filter")?.Value);
                    Assert.Equal("400", backingTrack.Element("FramesPerPixel")?.Value);
                    // FramePadding = -2.0s * 44100 = -88200
                    Assert.Equal("-88200", backingTrack.Element("FramePadding")?.Value);

                    var asset = root.Element("Assets")?.Element("Asset");
                    Assert.NotNull(asset);
                    Assert.Equal("backing-track.ogg", asset.Element("OriginalFilePath")?.Value);
                    Assert.Equal(expectedUuid, asset.Element("OriginalFileSha1")?.Value);
                    Assert.Equal(expectedAssetPath, asset.Element("EmbeddedFilePath")?.Value);

                    var syncPoints = root.Element("MasterTrack")
                        ?.Element("Automations")
                        ?.Elements("Automation")
                        .Where(a => a.Element("Type")?.Value == "SyncPoint")
                        .ToList();

                    Assert.NotNull(syncPoints);
                    Assert.Equal(2, syncPoints.Count);
                    Assert.Equal("0", syncPoints[0].Element("Bar")?.Value);
                    Assert.Equal("0", syncPoints[0].Element("Position")?.Value);
                    Assert.Equal("0", syncPoints[0].Element("Value")?.Element("FrameOffset")?.Value);
                    Assert.Equal("120", syncPoints[0].Element("Value")?.Element("ModifiedTempo")?.Value);

                    Assert.Equal("1", syncPoints[1].Element("Bar")?.Value);
                    Assert.Equal("1", syncPoints[1].Element("Position")?.Value);
                    Assert.Equal("176400", syncPoints[1].Element("Value")?.Element("FrameOffset")?.Value);
                    Assert.Equal("120", syncPoints[1].Element("Value")?.Element("ModifiedTempo")?.Value);
                }
            }
        }

        [Fact]
        public void ExportGp_WithTempoChange_PrunesSteadyBarsAndPinsTempoTransition()
        {
            var track = new Track
            {
                Identifier = "lead",
                Name = "Lead",
                Instrument = Track.InstrumentType.Guitar,
                NumStrings = 6,
                Tuning = new[] { 40, 45, 50, 55, 59, 64 },
                AverageBeatsPerMinute = 135f,
                Bars = new List<Bar>
                {
                    // Bars 0-1: exact 120 BPM (2.0s per 4/4 bar)
                    new Bar { Start = 10.0f, End = 12.0f, TimeNominator = 4, TimeDenominator = 4, BeatsPerMinute = 120, BeatTimes = new List<float> { 10.0f, 10.5f, 11.0f, 11.5f, 12.0f } },
                    new Bar { Start = 12.0f, End = 14.0f, TimeNominator = 4, TimeDenominator = 4, BeatsPerMinute = 120, BeatTimes = new List<float> { 12.0f, 12.5f, 13.0f, 13.5f, 14.0f } },
                    // Bars 2-3: exact 150 BPM (1.6s per 4/4 bar)
                    new Bar { Start = 14.0f, End = 15.6f, TimeNominator = 4, TimeDenominator = 4, BeatsPerMinute = 150, BeatTimes = new List<float> { 14.0f, 14.4f, 14.8f, 15.2f, 15.6f } },
                    new Bar { Start = 15.6f, End = 17.2f, TimeNominator = 4, TimeDenominator = 4, BeatsPerMinute = 150, BeatTimes = new List<float> { 15.6f, 16.0f, 16.4f, 16.8f, 17.2f } }
                }
            };
            var score = new Score { Title = "Tempo Shift", Artist = "Test", Tracks = new List<Track> { track } };
            var audio = new BackingAudioTrack { AudioData = new byte[] { 1, 2, 3, 4 }, FileExtension = ".ogg", SongOffsetSeconds = -10.0 };

            string xml = new Gp8Exporter().BuildGpifXml(score, audio);
            var root = XDocument.Parse(xml).Root;

            Assert.Equal("-441000", root.Element("BackingTrack")?.Element("FramePadding")?.Value);

            var syncPoints = root.Element("MasterTrack")
                ?.Element("Automations")
                ?.Elements("Automation")
                .Where(a => a.Element("Type")?.Value == "SyncPoint")
                .ToList();

            Assert.NotNull(syncPoints);
            // Bar 1 and Bar 3 downbeats are pruned; Bar 0, Bar 2 (transition), and Bar 3 end remain.
            Assert.Equal(3, syncPoints.Count);

            Assert.Equal("0", syncPoints[0].Element("Bar")?.Value);
            Assert.Equal("0", syncPoints[0].Element("Position")?.Value);
            Assert.Equal("0", syncPoints[0].Element("Value")?.Element("FrameOffset")?.Value);
            Assert.Equal("120", syncPoints[0].Element("Value")?.Element("ModifiedTempo")?.Value);

            Assert.Equal("2", syncPoints[1].Element("Bar")?.Value);
            Assert.Equal("0", syncPoints[1].Element("Position")?.Value);
            Assert.Equal("176400", syncPoints[1].Element("Value")?.Element("FrameOffset")?.Value);
            Assert.Equal(150.0, double.Parse(syncPoints[1].Element("Value")?.Element("ModifiedTempo")?.Value, System.Globalization.CultureInfo.InvariantCulture), 3);

            Assert.Equal("3", syncPoints[2].Element("Bar")?.Value);
            Assert.Equal("1", syncPoints[2].Element("Position")?.Value);
            Assert.Equal("317520", syncPoints[2].Element("Value")?.Element("FrameOffset")?.Value);
            Assert.Equal(150.0, double.Parse(syncPoints[2].Element("Value")?.Element("ModifiedTempo")?.Value, System.Globalization.CultureInfo.InvariantCulture), 3);
        }

        [Fact]
        public void ExportGp_WithSubBarRubato_EmitsFractionalPositionSyncPoint()
        {
            var track = new Track
            {
                Identifier = "lead",
                Name = "Lead",
                Instrument = Track.InstrumentType.Guitar,
                NumStrings = 6,
                Tuning = new[] { 40, 45, 50, 55, 59, 64 },
                AverageBeatsPerMinute = 120f,
                Bars = new List<Bar>
                {
                    new Bar { Start = 2.0f, End = 4.0f, TimeNominator = 4, TimeDenominator = 4, BeatsPerMinute = 120, BeatTimes = new List<float> { 2.0f, 2.5f, 3.0f, 3.5f, 4.0f } },
                    // First half of Bar 1 is 120 BPM (4.0 -> 5.0), second half slows to 85.71429 BPM (5.0 -> 6.4).
                    // Beat 2 (Pos=0.5) at 5.0s deviates by 200ms from linear 5.2s (>25ms threshold).
                    new Bar { Start = 4.0f, End = 6.4f, TimeNominator = 4, TimeDenominator = 4, BeatsPerMinute = 100, BeatTimes = new List<float> { 4.0f, 4.5f, 5.0f, 5.7f, 6.4f } }
                }
            };
            var score = new Score { Title = "Rubato", Artist = "Test", Tracks = new List<Track> { track } };
            var audio = new BackingAudioTrack { AudioData = new byte[] { 9, 8, 7, 6 }, FileExtension = ".ogg", SongOffsetSeconds = -2.0 };

            string xml = new Gp8Exporter().BuildGpifXml(score, audio);
            var root = XDocument.Parse(xml).Root;

            var syncPoints = root.Element("MasterTrack")
                ?.Element("Automations")
                ?.Elements("Automation")
                .Where(a => a.Element("Type")?.Value == "SyncPoint")
                .ToList();

            Assert.NotNull(syncPoints);
            Assert.Equal(3, syncPoints.Count);

            // Segment 0: Bar 0 Pos 0 (2.0s) -> Bar 1 Pos 0.5 (5.0s) = 6 quarter notes in 3.0s => 120 BPM
            Assert.Equal("0", syncPoints[0].Element("Bar")?.Value);
            Assert.Equal("0", syncPoints[0].Element("Position")?.Value);
            Assert.Equal("120", syncPoints[0].Element("Value")?.Element("ModifiedTempo")?.Value);

            // Segment 1: Bar 1 Pos 0.5 (5.0s, FrameOffset 132300) -> Bar 1 Pos 1 (6.4s) = 2 quarter notes in 1.4s => ~85.71429 BPM
            Assert.Equal("1", syncPoints[1].Element("Bar")?.Value);
            Assert.Equal("0.5", syncPoints[1].Element("Position")?.Value);
            Assert.Equal("132300", syncPoints[1].Element("Value")?.Element("FrameOffset")?.Value);
            Assert.Equal(85.71429, double.Parse(syncPoints[1].Element("Value")?.Element("ModifiedTempo")?.Value, System.Globalization.CultureInfo.InvariantCulture), 3);

            // End anchor: Bar 1 Pos 1 (6.4s, FrameOffset 194040)
            Assert.Equal("1", syncPoints[2].Element("Bar")?.Value);
            Assert.Equal("1", syncPoints[2].Element("Position")?.Value);
            Assert.Equal("194040", syncPoints[2].Element("Value")?.Element("FrameOffset")?.Value);
            Assert.Equal(85.71429, double.Parse(syncPoints[2].Element("Value")?.Element("ModifiedTempo")?.Value, System.Globalization.CultureInfo.InvariantCulture), 3);
        }
    }
}
