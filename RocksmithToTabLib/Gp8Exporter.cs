using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace RocksmithToTabLib
{
    /// <summary>
    /// Exports Scores to native Guitar Pro 7/8 (.gp) ZIP containers with GP8 score.gpif XML
    /// and optional Guitar Pro 8 embedded backing audio + error-bounded SyncPoints.
    /// </summary>
    public class Gp8Exporter
    {
        // Guitar Pro 8 always expresses BackingTrack FramePadding and SyncPoint FrameOffset at 44,100 Hz,
        // independent of the embedded audio file's actual sample rate.
        public const int GpSyncSampleRate = 44100;

        // Maximum allowed interpolation drift (seconds) when pruning redundant bar SyncPoints.
        public const double MaxSyncDriftSeconds = 0.010;

        // Minimum deviation (seconds) from linear bar timing before emitting an interior sub-bar SyncPoint.
        public const double SubBarDeviationThresholdSeconds = 0.025;

        public void ExportGp(Score score, string fileName, BackingAudioTrack backingAudio = null)
        {
            using (var file = File.Open(fileName, FileMode.Create, FileAccess.Write))
            {
                ExportGp(score, file, backingAudio);
            }
        }

        public void ExportGp(Score score, Stream outputStream, BackingAudioTrack backingAudio = null)
        {
            bool hasAudio = backingAudio?.AudioData != null && backingAudio.AudioData.Length > 0;
            string audioExt = NormalizeAudioExtension(backingAudio?.FileExtension);
            string assetSha1Uuid = hasAudio ? ComputeAssetSha1Uuid(backingAudio.AudioData) : null;
            string assetPath = hasAudio ? $"Content/Assets/{assetSha1Uuid}{audioExt}" : null;

            string gpifXml = BuildGpifXml(score, hasAudio ? backingAudio : null, assetPath);
            byte[] binaryStylesheet = BuildBinaryStylesheet();
            byte[] partConfig = BuildPartConfiguration(score);
            byte[] layoutConfig = BuildLayoutConfiguration(score);
            byte[] metaJson = BuildMetaJson(hasAudio);
            byte[] preferencesJson = BuildPreferencesJson(hasAudio);

            using (var zip = new ZipArchive(outputStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteZipEntry(zip, "VERSION", Encoding.UTF8.GetBytes("7.0"));
                WriteZipEntry(zip, "meta.json", metaJson);
                zip.CreateEntry("Content/");
                if (hasAudio)
                {
                    zip.CreateEntry("Content/Assets/");
                }
                WriteZipEntry(zip, "Content/BinaryStylesheet", binaryStylesheet);
                WriteZipEntry(zip, "Content/PartConfiguration", partConfig);
                WriteZipEntry(zip, "Content/LayoutConfiguration", layoutConfig);
                WriteZipEntry(zip, "Content/Preferences.json", preferencesJson);
                WriteZipEntry(zip, "Content/score.gpif", new UTF8Encoding(false).GetBytes(gpifXml));

                if (hasAudio)
                {
                    WriteZipEntry(zip, assetPath, backingAudio.AudioData, CompressionLevel.NoCompression);
                }
            }
        }

        public string BuildGpifXml(Score score, BackingAudioTrack backingAudio = null, string assetPath = null)
        {
            bool hasAudio = backingAudio?.AudioData != null && backingAudio.AudioData.Length > 0;
            string audioExt = NormalizeAudioExtension(backingAudio?.FileExtension);
            string assetSha1Uuid = hasAudio ? ComputeAssetSha1Uuid(backingAudio.AudioData) : null;
            if (hasAudio && string.IsNullOrEmpty(assetPath))
            {
                assetPath = $"Content/Assets/{assetSha1Uuid}{audioExt}";
            }

            var gpif = new XElement("GPIF");
            gpif.Add(new XElement("GPVersion", "8.1.3"));
            gpif.Add(new XElement("GPRevision",
                new XAttribute("required", "12024"),
                new XAttribute("recommended", "13000"),
                "13007"));
            gpif.Add(new XElement("Encoding",
                new XElement("EncodingDescription", "GP8")));

            gpif.Add(BuildScoreElement(score));

            // Determine master bar list from the longest track so multi-track scores never drop trailing bars
            var primaryTrack = score.Tracks.OrderByDescending(t => t.Bars.Count).FirstOrDefault();
            int totalBars = primaryTrack?.Bars.Count ?? 0;

            long framePadding = 0;
            if (hasAudio && primaryTrack != null && totalBars > 0)
            {
                // In Rocksmith 2014, bar.Start (from ebeats[].Time) is already the absolute
                // timestamp in seconds from the start of the .wem/.ogg audio file (including
                // any baked-in leading silence, e.g. 10.0s on ODLCs). Do not add SongOffset.
                double firstBarAudioSeconds = Math.Max(0.0, primaryTrack.Bars[0].Start);
                framePadding = -(long)Math.Round(firstBarAudioSeconds * GpSyncSampleRate, MidpointRounding.AwayFromZero);
            }

            gpif.Add(BuildMasterTrackElement(score, primaryTrack, hasAudio ? backingAudio : null, framePadding));

            if (hasAudio)
            {
                gpif.Add(BuildBackingTrackElement(framePadding));
            }

            gpif.Add(new XElement("AudioTracks"));

            var tracksEl = new XElement("Tracks");
            var masterBarsEl = new XElement("MasterBars");
            var barsEl = new XElement("Bars");
            var voicesEl = new XElement("Voices");
            var beatsEl = new XElement("Beats");
            var notesEl = new XElement("Notes");
            var rhythmsEl = new XElement("Rhythms");

            var barLookup = new Dictionary<string, int>();
            var voiceLookup = new Dictionary<string, int>();
            var beatLookup = new Dictionary<string, int>();
            var noteLookup = new Dictionary<string, int>();
            var rhythmLookup = new Dictionary<string, int>();

            int nextBarId = 0, nextVoiceId = 0, nextBeatId = 0, nextNoteId = 0, nextRhythmId = 0;

            var masterBarTrackBarIds = new List<int>[totalBars];
            var masterBarSections = new string[totalBars];
            for (int b = 0; b < totalBars; ++b)
                masterBarTrackBarIds[b] = new List<int>(score.Tracks.Count);

            int curChannel = 0;
            int curPort = 0;

            for (int tIdx = 0; tIdx < score.Tracks.Count; ++tIdx)
            {
                var track = score.Tracks[tIdx];
                int primaryChan = curChannel++;
                if (curChannel == 9) curChannel++;
                int secondaryChan = curChannel++;
                if (curChannel == 9) curChannel++;
                if (curChannel >= 15) { curChannel = 0; curPort++; }

                tracksEl.Add(BuildTrackElement(track, tIdx, curPort, primaryChan, secondaryChan));

                int maxStrings = Math.Max(6, track.NumStrings);
                var hopo = new bool[maxStrings];
                var link = new bool[maxStrings];
                int prevChordId = -1;

                for (int b = 0; b < totalBars; ++b)
                {
                    var bar = b < track.Bars.Count ? track.Bars[b] : CreateRestBar(primaryTrack.Bars[b]);
                    var beatIds = new List<int>();

                    if (bar.Chords.Count == 0)
                    {
                        var restChord = new Chord { Duration = Math.Max(2, bar.GetBarDuration()) };
                        beatIds.Add(GetOrAddBeat(restChord, track, hopo, link, ref prevChordId,
                            beatsEl, beatLookup, ref nextBeatId,
                            notesEl, noteLookup, ref nextNoteId,
                            rhythmsEl, rhythmLookup, ref nextRhythmId));
                    }
                    else
                    {
                        foreach (var chord in bar.Chords)
                        {
                            if (!string.IsNullOrEmpty(chord.Section) && string.IsNullOrEmpty(masterBarSections[b]))
                            {
                                masterBarSections[b] = chord.Section;
                            }

                            beatIds.Add(GetOrAddBeat(chord, track, hopo, link, ref prevChordId,
                                beatsEl, beatLookup, ref nextBeatId,
                                notesEl, noteLookup, ref nextNoteId,
                                rhythmsEl, rhythmLookup, ref nextRhythmId));
                        }
                    }

                    string beatsStr = string.Join(" ", beatIds);
                    if (!voiceLookup.TryGetValue(beatsStr, out int voiceId))
                    {
                        voiceId = nextVoiceId++;
                        voiceLookup[beatsStr] = voiceId;
                        voicesEl.Add(new XElement("Voice",
                            new XAttribute("id", voiceId),
                            new XElement("Beats", beatsStr)));
                    }

                    string clef = track.Instrument == Track.InstrumentType.Bass ? "F4" : "G2";
                    string barKey = $"{clef}|{voiceId}";
                    if (!barLookup.TryGetValue(barKey, out int gpBarId))
                    {
                        gpBarId = nextBarId++;
                        barLookup[barKey] = gpBarId;
                        barsEl.Add(new XElement("Bar",
                            new XAttribute("id", gpBarId),
                            new XElement("Clef", clef),
                            new XElement("Voices", $"{voiceId} -1 -1 -1")));
                    }

                    masterBarTrackBarIds[b].Add(gpBarId);
                }
            }

            for (int b = 0; b < totalBars; ++b)
            {
                var templateBar = primaryTrack.Bars[b];
                var mb = new XElement("MasterBar",
                    new XElement("Key",
                        new XElement("AccidentalCount", 0),
                        new XElement("Mode", "Major"),
                        new XElement("TransposeAs", "Sharps")),
                    new XElement("Time", $"{templateBar.TimeNominator}/{templateBar.TimeDenominator}"));

                if (!string.IsNullOrEmpty(masterBarSections[b]))
                {
                    mb.Add(new XElement("Section",
                        new XElement("Letter", new XCData(string.Empty)),
                        new XElement("Text", new XCData(masterBarSections[b]))));
                }

                mb.Add(new XElement("Bars", string.Join(" ", masterBarTrackBarIds[b])));
                masterBarsEl.Add(mb);
            }

            gpif.Add(tracksEl);
            gpif.Add(masterBarsEl);
            gpif.Add(barsEl);
            gpif.Add(voicesEl);
            gpif.Add(beatsEl);
            gpif.Add(notesEl);
            gpif.Add(rhythmsEl);

            if (hasAudio)
            {
                string originalFileName = $"backing-track{audioExt}";
                gpif.Add(new XElement("Assets",
                    new XElement("Asset",
                        new XAttribute("id", "0"),
                        new XElement("OriginalFilePath", new XCData(originalFileName)),
                        new XElement("OriginalFileSha1", new XCData(assetSha1Uuid)),
                        new XElement("EmbeddedFilePath", new XCData(assetPath)))));
            }

            var doc = new XDocument(new XDeclaration("1.0", "utf-8", null), gpif);
            var settings = new XmlWriterSettings
            {
                Encoding = new UTF8Encoding(false),
                Indent = true,
                OmitXmlDeclaration = false
            };
            using (var sw = new Utf8StringWriter())
            {
                using (var xw = XmlWriter.Create(sw, settings))
                {
                    doc.Save(xw);
                }
                return sw.ToString();
            }
        }

        private static XElement BuildScoreElement(Score score)
        {
            return new XElement("Score",
                new XElement("Title", new XCData(score.Title ?? string.Empty)),
                new XElement("SubTitle", new XCData(string.Empty)),
                new XElement("Artist", new XCData(score.Artist ?? string.Empty)),
                new XElement("Album", new XCData(score.Album ?? string.Empty)),
                new XElement("Words", new XCData(score.Artist ?? string.Empty)),
                new XElement("Music", new XCData(score.Artist ?? string.Empty)),
                new XElement("WordsAndMusic", new XCData(score.Artist ?? string.Empty)),
                new XElement("Copyright", new XCData(string.Empty)),
                new XElement("Tabber", new XCData(score.Tabber ?? string.Empty)),
                new XElement("Instructions", new XCData(string.Empty)),
                new XElement("Notices", new XCData(score.Comments != null ? string.Join("\n", score.Comments) : string.Empty)),
                new XElement("FirstPageHeader", new XCData(string.Empty)),
                new XElement("FirstPageFooter", new XCData(string.Empty)),
                new XElement("PageHeader", new XCData(string.Empty)),
                new XElement("PageFooter", new XCData(string.Empty)),
                new XElement("ScoreSystemsDefaultLayout", "4"),
                new XElement("ScoreSystemsLayout", "4"),
                new XElement("ScoreZoomPolicy", "Value"),
                new XElement("ScoreZoom", "1"),
                new XElement("MultiVoice", "0>"));
        }

        private readonly struct SyncAnchor
        {
            public readonly int BarIndex;
            public readonly double Position;
            public readonly double QuarterPos;
            public readonly double AudioSec;
            public readonly int OriginalTempo;

            public SyncAnchor(int barIndex, double position, double quarterPos, double audioSec, int originalTempo)
            {
                BarIndex = barIndex;
                Position = position;
                QuarterPos = quarterPos;
                AudioSec = audioSec;
                OriginalTempo = originalTempo;
            }
        }

        private static List<SyncAnchor> BuildPrunedSyncAnchors(Track primaryTrack)
        {
            var candidates = new List<SyncAnchor>();
            double cumulativeQuarters = 0.0;
            double prevAudioSec = -1.0;

            for (int i = 0; i < primaryTrack.Bars.Count; ++i)
            {
                var bar = primaryTrack.Bars[i];
                int nom = Math.Max(1, bar.TimeNominator);
                int den = Math.Max(1, bar.TimeDenominator);
                double barQuarters = nom * (4.0 / den);
                double barStartSec = Math.Max(0.0, bar.Start);
                double barEndSec = Math.Max(barStartSec + 0.05, bar.End);
                int displayBpm = Math.Max(20, bar.BeatsPerMinute);

                if (candidates.Count == 0 || barStartSec > prevAudioSec + 0.001)
                {
                    candidates.Add(new SyncAnchor(i, 0.0, cumulativeQuarters, barStartSec, displayBpm));
                    prevAudioSec = barStartSec;
                }

                // Sub-bar SyncPoints for rubato, fermatas, or mid-bar tempo shifts
                if (nom > 1 && bar.BeatTimes != null && bar.BeatTimes.Count > 1)
                {
                    double barSpan = barEndSec - barStartSec;
                    for (int k = 1; k < nom && k < bar.BeatTimes.Count; ++k)
                    {
                        double pos = (double)k / nom;
                        double beatSec = bar.BeatTimes[k];
                        if (beatSec <= prevAudioSec + 0.005 || beatSec >= barEndSec - 0.005)
                            continue;

                        double linearSec = barStartSec + barSpan * pos;
                        if (Math.Abs(beatSec - linearSec) > SubBarDeviationThresholdSeconds)
                        {
                            candidates.Add(new SyncAnchor(i, pos, cumulativeQuarters + barQuarters * pos, beatSec, displayBpm));
                            prevAudioSec = beatSec;
                        }
                    }
                }

                cumulativeQuarters += barQuarters;
            }

            // Final bar end anchor (Position = 1), matching native Guitar Pro 8 exports
            int lastIdx = primaryTrack.Bars.Count - 1;
            var lastBar = primaryTrack.Bars[lastIdx];
            double lastEndSec = Math.Max(prevAudioSec + 0.01, lastBar.End);
            candidates.Add(new SyncAnchor(lastIdx, 1.0, cumulativeQuarters, lastEndSec, Math.Max(20, lastBar.BeatsPerMinute)));

            if (candidates.Count <= 2)
                return candidates;

            // Error-bounded greedy line simplification: drop redundant intermediate anchors
            // only when linear musical-time interpolation stays within MaxSyncDriftSeconds (10 ms)
            // of every skipped anchor.
            var kept = new List<SyncAnchor> { candidates[0] };
            int cur = 0;
            int n = candidates.Count;

            while (cur < n - 1)
            {
                int best = cur + 1;
                for (int next = cur + 2; next < n; ++next)
                {
                    double dqTotal = candidates[next].QuarterPos - candidates[cur].QuarterPos;
                    double dtTotal = candidates[next].AudioSec - candidates[cur].AudioSec;
                    if (dqTotal <= 0.0 || dtTotal <= 0.0)
                        break;

                    bool withinTolerance = true;
                    for (int mid = cur + 1; mid < next; ++mid)
                    {
                        double frac = (candidates[mid].QuarterPos - candidates[cur].QuarterPos) / dqTotal;
                        double predictedSec = candidates[cur].AudioSec + dtTotal * frac;
                        if (Math.Abs(predictedSec - candidates[mid].AudioSec) > MaxSyncDriftSeconds)
                        {
                            withinTolerance = false;
                            break;
                        }
                    }

                    if (withinTolerance)
                        best = next;
                    else
                        break;
                }

                kept.Add(candidates[best]);
                cur = best;
            }

            return kept;
        }

        private static XElement BuildMasterTrackElement(Score score, Track primaryTrack, BackingAudioTrack backingAudio, long framePadding)
        {
            var masterTrack = new XElement("MasterTrack");
            masterTrack.Add(new XElement("Tracks", string.Join(" ", Enumerable.Range(0, score.Tracks.Count))));

            var automations = new XElement("Automations");
            int lastTempo = -1;
            int initialBpm = primaryTrack != null && primaryTrack.Bars.Count > 0
                ? Math.Max(20, primaryTrack.Bars[0].BeatsPerMinute)
                : (primaryTrack != null && primaryTrack.AverageBeatsPerMinute > 0 ? (int)Math.Round(primaryTrack.AverageBeatsPerMinute) : 120);

            if (primaryTrack != null)
            {
                for (int i = 0; i < primaryTrack.Bars.Count; ++i)
                {
                    var bar = primaryTrack.Bars[i];
                    int bpm = Math.Max(20, bar.BeatsPerMinute);
                    if (bpm != lastTempo)
                    {
                        automations.Add(new XElement("Automation",
                            new XElement("Type", "Tempo"),
                            new XElement("Linear", "false"),
                            new XElement("Bar", i),
                            new XElement("Position", "0"),
                            new XElement("Visible", "true"),
                            new XElement("Value", $"{bpm} 2")));
                        lastTempo = bpm;
                    }
                }

                if (backingAudio != null && primaryTrack.Bars.Count > 0)
                {
                    var anchors = BuildPrunedSyncAnchors(primaryTrack);
                    double lastSegmentBpm = initialBpm;

                    for (int i = 0; i < anchors.Count; ++i)
                    {
                        var anchor = anchors[i];
                        long frameOffset = (long)Math.Round(anchor.AudioSec * GpSyncSampleRate, MidpointRounding.AwayFromZero) + framePadding;

                        double modifiedTempo;
                        if (i < anchors.Count - 1)
                        {
                            var next = anchors[i + 1];
                            double dq = next.QuarterPos - anchor.QuarterPos;
                            double dt = Math.Max(0.001, next.AudioSec - anchor.AudioSec);
                            modifiedTempo = Math.Clamp((dq * 60.0) / dt, 20.0, 400.0);
                            lastSegmentBpm = modifiedTempo;
                        }
                        else
                        {
                            modifiedTempo = lastSegmentBpm;
                        }

                        automations.Add(new XElement("Automation",
                            new XElement("Type", "SyncPoint"),
                            new XElement("Linear", "false"),
                            new XElement("Bar", anchor.BarIndex),
                            new XElement("Position", anchor.Position.ToString("0.######", CultureInfo.InvariantCulture)),
                            new XElement("Visible", "true"),
                            new XElement("Value",
                                new XElement("BarIndex", anchor.BarIndex),
                                new XElement("BarOccurrence", 0),
                                new XElement("ModifiedTempo", modifiedTempo.ToString("0.#####", CultureInfo.InvariantCulture)),
                                new XElement("OriginalTempo", anchor.OriginalTempo.ToString(CultureInfo.InvariantCulture)),
                                new XElement("FrameOffset", frameOffset.ToString(CultureInfo.InvariantCulture)))));
                    }
                }
            }
            else
            {
                automations.Add(new XElement("Automation",
                    new XElement("Type", "Tempo"),
                    new XElement("Linear", "false"),
                    new XElement("Bar", 0),
                    new XElement("Position", "0"),
                    new XElement("Visible", "true"),
                    new XElement("Value", $"{initialBpm} 2")));
            }

            masterTrack.Add(automations);
            return masterTrack;
        }

        private static XElement BuildBackingTrackElement(long framePadding)
        {
            return new XElement("BackingTrack",
                new XElement("IconId", "21"),
                new XElement("Color", "0 0 0"),
                new XElement("Name", new XCData("Audio Track")),
                new XElement("ShortName", new XCData("a.track")),
                new XElement("PlaybackState", "Default"),
                new XElement("ChannelStrip",
                    new XElement("Parameters", "0.500000 0.500000 0.500000 0.500000 0.500000 0.500000 0.500000 0.500000 0.500000 0.000000 0.500000 0.500000 0.800000 0.500000 0.500000 0.500000")),
                new XElement("Enabled", "true"),
                new XElement("Source", "Local"),
                new XElement("AssetId", "0"),
                new XElement("YouTubeVideoUrl", string.Empty),
                new XElement("Filter", "6"),
                new XElement("FramesPerPixel", "400"),
                new XElement("FramePadding", framePadding.ToString(CultureInfo.InvariantCulture)),
                new XElement("Semitones", "0"),
                new XElement("Cents", "0"));
        }

        private static XElement BuildTrackElement(Track track, int trackIndex, int port, int primaryChannel, int secondaryChannel)
        {
            bool isBass = track.Instrument == Track.InstrumentType.Bass;
            int midiProgram = isBass ? 33 : 29;
            int iconId = isBass ? 5 : 4;
            string instName = isBass ? "Electric Bass" : "Electric Guitar";
            string instType = isBass ? "electricBass" : "electricGuitar";
            string soundbank = isBass ? "Bass" : "Guitar";
            string soundPath = isBass ? "Stringed/Basses/Clean Bass" : "Stringed/Electric Guitars/Overdrive Guitar";
            string soundName = isBass ? "Electric Bass" : "Overdrive Guitar";

            var pitches = track.Tuning.Take(track.NumStrings).ToList();
            while (pitches.Count < track.NumStrings)
                pitches.Add(40);

            var staffProps = new XElement("Properties",
                new XElement("Property", new XAttribute("name", "CapoFret"), new XElement("Fret", track.Capo)),
                new XElement("Property", new XAttribute("name", "FretCount"), new XElement("Fret", 24)),
                new XElement("Property",
                    new XAttribute("name", "Tuning"),
                    new XElement("Pitches", string.Join(" ", pitches)),
                    new XElement("Instrument", isBass ? "Bass" : "Guitar"),
                    new XElement("Label", new XCData(string.Empty)),
                    new XElement("LabelVisible", "false")),
                new XElement("Property", new XAttribute("name", "PartialCapoFret"), new XElement("Fret", 0)),
                new XElement("Property", new XAttribute("name", "PartialCapoStringFlags"),
                    new XElement("Bitset", new string('0', track.NumStrings))),
                BuildDiagramCollection(track, "DiagramCollection"),
                BuildDiagramCollection(track, "DiagramWorkingSet"));

            var color = track.Color != null && track.Color.Length >= 3
                ? $"{track.Color[0]} {track.Color[1]} {track.Color[2]}"
                : "255 0 0";

            return new XElement("Track",
                new XAttribute("id", trackIndex),
                new XElement("Name", new XCData(track.Name ?? $"Track {trackIndex + 1}")),
                new XElement("ShortName", new XCData(track.Name ?? $"Trk {trackIndex + 1}")),
                new XElement("Color", color),
                new XElement("SystemsDefautLayout", "3"),
                new XElement("SystemsLayout", "3"),
                new XElement("AutoBrush"),
                new XElement("PalmMute", "0"),
                new XElement("PlayingStyle", "StringedPick"),
                new XElement("UseOneChannelPerString"),
                new XElement("IconId", iconId),
                new XElement("InstrumentSet",
                    new XElement("Name", instName),
                    new XElement("Type", instType),
                    new XElement("LineCount", "5"),
                    new XElement("Elements",
                        new XElement("Element",
                            new XElement("Name", "Pitched"),
                            new XElement("Type", "pitched"),
                            new XElement("SoundbankName", soundbank),
                            new XElement("Articulations",
                                new XElement("Articulation",
                                    new XElement("Name", string.Empty),
                                    new XElement("StaffLine", "0"),
                                    new XElement("Noteheads", "noteheadBlack noteheadHalf noteheadWhole"),
                                    new XElement("TechniquePlacement", "outside"),
                                    new XElement("TechniqueSymbol"),
                                    new XElement("InputMidiNumbers"),
                                    new XElement("OutputRSESound"),
                                    new XElement("OutputMidiNumber", "0")))))),
                new XElement("Transpose",
                    new XElement("Chromatic", "0"),
                    new XElement("Octave", "-1")),
                new XElement("RSE",
                    new XElement("ChannelStrip",
                        new XAttribute("version", "E56"),
                        new XElement("Parameters", "0.5 0.5 0.5 0.5 0.5 0.5 0.5 0.5 0.5 1 0.5 0.5 0.8 0.5 0.5 0.5"))),
                new XElement("ForcedSound", "-1"),
                new XElement("Sounds",
                    new XElement("Sound",
                        new XElement("Name", new XCData(soundName)),
                        new XElement("Label", new XCData(soundName)),
                        new XElement("Path", soundPath),
                        new XElement("Role", "Factory"),
                        new XElement("MIDI",
                            new XElement("LSB", "0"),
                            new XElement("MSB", "0"),
                            new XElement("Program", midiProgram)))),
                new XElement("MidiConnection",
                    new XElement("Port", port),
                    new XElement("PrimaryChannel", primaryChannel),
                    new XElement("SecondaryChannel", secondaryChannel),
                    new XElement("ForeOneChannelPerString", "false")),
                new XElement("PlaybackState", "Default"),
                new XElement("AudioEngineState", "MIDI"),
                new XElement("Lyrics", new XAttribute("dispatched", "true")),
                new XElement("Staves",
                    new XElement("Staff", staffProps)),
                new XElement("Automations"));
        }

        private static XElement BuildDiagramCollection(Track track, string propertyName)
        {
            var itemsEl = new XElement("Items");
            var usedChords = new HashSet<int>(
                track.Bars.SelectMany(b => b.Chords.Where(c => c.ChordId != -1).Select(c => c.ChordId)));

            foreach (var kvp in track.ChordTemplates)
            {
                if (string.IsNullOrEmpty(kvp.Value.Name) || !usedChords.Contains(kvp.Key))
                    continue;

                int minFret = 100;
                int maxFret = 0;
                int strCount = Math.Min(track.NumStrings, kvp.Value.Frets.Length);
                for (int s = 0; s < strCount; ++s)
                {
                    if (kvp.Value.Frets[s] > 0)
                    {
                        minFret = Math.Min(kvp.Value.Frets[s], minFret);
                        maxFret = Math.Max(kvp.Value.Frets[s], maxFret);
                    }
                }
                if (maxFret > 5 && minFret <= maxFret)
                    minFret = Math.Max(0, minFret - 1);
                else
                    minFret = 0;

                int fretCount = Math.Max(5, maxFret - minFret);
                var diagram = new XElement("Diagram",
                    new XAttribute("stringCount", strCount),
                    new XAttribute("fretCount", fretCount),
                    new XAttribute("baseFret", minFret),
                    new XAttribute("barStates", string.Join(" ", Enumerable.Repeat("1", strCount))));

                for (int s = 0; s < strCount; ++s)
                {
                    int f = kvp.Value.Frets[s];
                    if (f >= 0)
                    {
                        diagram.Add(new XElement("Fret",
                            new XAttribute("string", s),
                            new XAttribute("fret", f == 0 ? 0 : Math.Max(0, f - minFret))));
                    }
                }

                var fingeringEl = new XElement("Fingering");
                for (int s = 0; s < strCount; ++s)
                {
                    int f = kvp.Value.Frets[s];
                    string finger = kvp.Value.Fingers[s] switch
                    {
                        1 => "Index",
                        2 => "Middle",
                        3 => "Ring",
                        4 => "Pinky",
                        _ => "None"
                    };
                    int relFret = f <= 0 ? f : Math.Max(0, f - minFret);
                    fingeringEl.Add(new XElement("Position",
                        new XAttribute("finger", finger),
                        new XAttribute("fret", relFret),
                        new XAttribute("string", s)));
                }
                diagram.Add(fingeringEl);

                itemsEl.Add(new XElement("Item",
                    new XAttribute("id", kvp.Value.ChordId),
                    new XAttribute("name", kvp.Value.Name),
                    diagram));
            }

            return new XElement("Property",
                new XAttribute("name", propertyName),
                itemsEl);
        }

        private static int GetOrAddBeat(
            Chord chord,
            Track track,
            bool[] hopo,
            bool[] link,
            ref int prevChordId,
            XElement beatsEl,
            Dictionary<string, int> beatLookup,
            ref int nextBeatId,
            XElement notesEl,
            Dictionary<string, int> noteLookup,
            ref int nextNoteId,
            XElement rhythmsEl,
            Dictionary<string, int> rhythmLookup,
            ref int nextRhythmId)
        {
            var noteIds = new List<int>(chord.Notes.Count);
            foreach (var kvp in chord.Notes.OrderBy(k => k.Key))
            {
                noteIds.Add(GetOrAddNote(kvp.Value, track, hopo, link, notesEl, noteLookup, ref nextNoteId));
            }

            for (int s = 0; s < link.Length; ++s)
            {
                if (!chord.Notes.ContainsKey(s))
                    link[s] = false;
            }

            int rhythmId = GetOrAddRhythm(chord.Duration, rhythmsEl, rhythmLookup, ref nextRhythmId);

            string chordRef = null;
            if (chord.ChordId != -1 && chord.ChordId != prevChordId &&
                track.ChordTemplates.TryGetValue(chord.ChordId, out var tmpl) &&
                !string.IsNullOrEmpty(tmpl.Name))
            {
                chordRef = chord.ChordId.ToString(CultureInfo.InvariantCulture);
            }
            prevChordId = chord.ChordId;

            var beatEl = new XElement("Beat");
            beatEl.Add(new XElement("Dynamic", "MF"));
            beatEl.Add(new XElement("Rhythm", new XAttribute("ref", rhythmId)));
            if (chord.Tremolo)
                beatEl.Add(new XElement("Tremolo", "1/8"));
            if (chordRef != null)
                beatEl.Add(new XElement("Chord", new XCData(chordRef)));
            if (!string.IsNullOrEmpty(chord.Section))
                beatEl.Add(new XElement("FreeText", new XCData(chord.Section)));
            if (noteIds.Count > 0)
                beatEl.Add(new XElement("Notes", string.Join(" ", noteIds)));

            var props = new XElement("Properties");
            if (chord.BrushDirection != Chord.BrushType.None)
            {
                props.Add(new XElement("Property",
                    new XAttribute("name", "Brush"),
                    new XElement("Direction", chord.BrushDirection == Chord.BrushType.Down ? "Down" : "Up")));
            }
            if (chord.Slapped)
                props.Add(new XElement("Property", new XAttribute("name", "Slapped"), new XElement("Enable")));
            if (chord.Popped)
                props.Add(new XElement("Property", new XAttribute("name", "Popped"), new XElement("Enable")));

            if (props.HasElements)
                beatEl.Add(props);

            string beatKey = beatEl.ToString(SaveOptions.DisableFormatting);
            if (!beatLookup.TryGetValue(beatKey, out int beatId))
            {
                beatId = nextBeatId++;
                beatLookup[beatKey] = beatId;
                beatEl.SetAttributeValue("id", beatId);
                beatsEl.Add(beatEl);
            }
            return beatId;
        }

        private static int GetOrAddNote(
            Note note,
            Track track,
            bool[] hopo,
            bool[] link,
            XElement notesEl,
            Dictionary<string, int> noteLookup,
            ref int nextNoteId)
        {
            var noteEl = new XElement("Note");
            var props = new XElement("Properties");

            int openMidi = (note.String >= 0 && note.String < track.Tuning.Length)
                ? track.Tuning[note.String]
                : 40;
            int midiPitch = Math.Clamp(openMidi + note.Fret + track.Capo, 0, 127);

            props.Add(BuildPitchProperty("ConcertPitch", midiPitch));
            props.Add(BuildPitchProperty("TransposedPitch", Math.Min(127, midiPitch + 12)));
            props.Add(new XElement("Property", new XAttribute("name", "String"), new XElement("String", note.String)));
            props.Add(new XElement("Property", new XAttribute("name", "Fret"), new XElement("Fret", note.Fret)));
            props.Add(new XElement("Property", new XAttribute("name", "Midi"), new XElement("Number", midiPitch)));

            if (note.PalmMuted)
                props.Add(new XElement("Property", new XAttribute("name", "PalmMuted"), new XElement("Enable")));
            if (note.Muted)
                props.Add(new XElement("Property", new XAttribute("name", "Muted"), new XElement("Enable")));

            if (note.String >= 0 && note.String < hopo.Length)
            {
                if (hopo[note.String])
                {
                    props.Add(new XElement("Property", new XAttribute("name", "HopoDestination"), new XElement("Enable")));
                    hopo[note.String] = false;
                }
                if (note.Hopo)
                {
                    props.Add(new XElement("Property", new XAttribute("name", "HopoOrigin"), new XElement("Enable")));
                    hopo[note.String] = true;
                }
            }

            if (note.Tapped)
                props.Add(new XElement("Property", new XAttribute("name", "Tapped"), new XElement("Enable")));

            if (note.Harmonic)
            {
                props.Add(new XElement("Property", new XAttribute("name", "HarmonicType"), new XElement("HType", "Natural")));
                props.Add(new XElement("Property", new XAttribute("name", "HarmonicFret"),
                    new XElement("HFret", note.Fret == 3 ? "3.2" : note.Fret.ToString(CultureInfo.InvariantCulture))));
            }
            else if (note.PinchHarmonic)
            {
                props.Add(new XElement("Property", new XAttribute("name", "HarmonicType"), new XElement("HType", "Pinch")));
                props.Add(new XElement("Property", new XAttribute("name", "HarmonicFret"), new XElement("HFret", "12")));
            }

            int slideFlag = note.Slide switch
            {
                Note.SlideType.ToNext => 2,
                Note.SlideType.UnpitchDown => 4,
                Note.SlideType.UnpitchUp => 8,
                _ => 0
            };
            if (slideFlag != 0)
                props.Add(new XElement("Property", new XAttribute("name", "Slide"), new XElement("Flags", slideFlag)));

            AddBendProperties(props, note);

            noteEl.Add(props);

            if (note.Accent)
                noteEl.Add(new XElement("Accent", "8"));

            if (note.String >= 0 && note.String < link.Length && (link[note.String] || note.LinkNext))
            {
                bool isOrigin = note.LinkNext && note.Slide != Note.SlideType.ToNext;
                noteEl.Add(new XElement("Tie",
                    new XAttribute("origin", isOrigin ? "true" : "false"),
                    new XAttribute("destination", link[note.String] ? "true" : "false")));
                link[note.String] = isOrigin;
            }

            if (note.Vibrato)
                noteEl.Add(new XElement("Vibrato", "Slight"));

            if (note.LeftFingering >= 0 && note.LeftFingering <= 4)
            {
                string[] fingerNames = { "P", "I", "M", "A", "C" };
                noteEl.Add(new XElement("LeftFingering", fingerNames[note.LeftFingering]));
            }

            noteEl.Add(new XElement("InstrumentArticulation", "0"));

            string noteKey = noteEl.ToString(SaveOptions.DisableFormatting);
            if (!noteLookup.TryGetValue(noteKey, out int noteId))
            {
                noteId = nextNoteId++;
                noteLookup[noteKey] = noteId;
                noteEl.SetAttributeValue("id", noteId);
                notesEl.Add(noteEl);
            }
            return noteId;
        }

        private static XElement BuildPitchProperty(string name, int midi)
        {
            string[] steps = { "C", "C", "D", "D", "E", "F", "F", "G", "G", "A", "A", "B" };
            string[] accidentals = { "", "#", "", "#", "", "", "#", "", "#", "", "#", "" };
            int noteClass = ((midi % 12) + 12) % 12;
            int octave = (midi / 12) - 1;

            return new XElement("Property",
                new XAttribute("name", name),
                new XElement("Pitch",
                    new XElement("Step", steps[noteClass]),
                    new XElement("Accidental", accidentals[noteClass]),
                    new XElement("Octave", octave)));
        }

        private static void AddBendProperties(XElement props, Note note)
        {
            if (note.BendValues == null || note.BendValues.Count == 0)
                return;

            float origin = note.BendValues.First().Step;
            float destination = note.BendValues.Last().Step;
            float middle = origin;
            float middleOffset1 = 0f;
            float middleOffset2 = 0f;
            float destinationOffset = note.BendValues.Last().RelativePosition;

            for (int i = 1; i < note.BendValues.Count - 1; ++i)
            {
                var bend = note.BendValues[i];
                if (bend.Step - origin > middle - origin)
                {
                    middle = bend.Step;
                    middleOffset1 = bend.RelativePosition;
                    middleOffset2 = bend.RelativePosition;
                }
                else if (Math.Abs(bend.Step - middle) < 0.001f)
                {
                    middleOffset2 = bend.RelativePosition;
                }
                if (Math.Abs(bend.Step - destination) < 0.001f)
                    destinationOffset = bend.RelativePosition;
                else
                    destinationOffset = note.BendValues.Last().RelativePosition;
            }

            if (origin <= 0.05f && middle <= 0.05f && destination <= 0.05f)
                return;

            props.Add(new XElement("Property", new XAttribute("name", "Bended"), new XElement("Enable")));
            props.Add(new XElement("Property", new XAttribute("name", "BendOriginOffset"), new XElement("Float", "0")));
            props.Add(new XElement("Property", new XAttribute("name", "BendOriginValue"),
                new XElement("Float", Math.Round(origin * 50.0).ToString(CultureInfo.InvariantCulture))));
            if (Math.Abs(middle - destination) > 0.01f)
            {
                props.Add(new XElement("Property", new XAttribute("name", "BendMiddleValue"),
                    new XElement("Float", Math.Round(middle * 50.0).ToString(CultureInfo.InvariantCulture))));
                props.Add(new XElement("Property", new XAttribute("name", "BendMiddleOffset1"),
                    new XElement("Float", Math.Round(middleOffset1 * 100.0).ToString(CultureInfo.InvariantCulture))));
                props.Add(new XElement("Property", new XAttribute("name", "BendMiddleOffset2"),
                    new XElement("Float", Math.Round(middleOffset2 * 100.0).ToString(CultureInfo.InvariantCulture))));
            }
            props.Add(new XElement("Property", new XAttribute("name", "BendDestinationOffset"),
                new XElement("Float", Math.Round(destinationOffset * 100.0).ToString(CultureInfo.InvariantCulture))));
            props.Add(new XElement("Property", new XAttribute("name", "BendDestinationValue"),
                new XElement("Float", Math.Round(destination * 50.0).ToString(CultureInfo.InvariantCulture))));
        }

        private static int GetOrAddRhythm(int duration, XElement rhythmsEl, Dictionary<string, int> rhythmLookup, ref int nextRhythmId)
        {
            string noteValue;
            int dots = 0;
            bool triplet = false;

            switch (duration)
            {
                case 192: noteValue = "Whole"; break;
                case 168: noteValue = "Half"; dots = 2; break;
                case 144: noteValue = "Half"; dots = 1; break;
                case 96: noteValue = "Half"; break;
                case 84: noteValue = "Quarter"; dots = 2; break;
                case 72: noteValue = "Quarter"; dots = 1; break;
                case 48: noteValue = "Quarter"; break;
                case 36: noteValue = "Eighth"; dots = 1; break;
                case 32: noteValue = "Quarter"; triplet = true; break;
                case 24: noteValue = "Eighth"; break;
                case 18: noteValue = "16th"; dots = 1; break;
                case 16: noteValue = "Eighth"; triplet = true; break;
                case 12: noteValue = "16th"; break;
                case 9: noteValue = "32nd"; dots = 1; break;
                case 8: noteValue = "16th"; triplet = true; break;
                case 6: noteValue = "32nd"; break;
                case 4: noteValue = "32nd"; triplet = true; break;
                case 3: noteValue = "64th"; break;
                case 2: noteValue = "64th"; triplet = true; break;
                default: noteValue = "Quarter"; break;
            }

            string key = $"{noteValue}|{dots}|{(triplet ? 1 : 0)}";
            if (!rhythmLookup.TryGetValue(key, out int id))
            {
                id = nextRhythmId++;
                rhythmLookup[key] = id;
                var el = new XElement("Rhythm",
                    new XAttribute("id", id),
                    new XElement("NoteValue", noteValue));
                if (dots > 0)
                    el.Add(new XElement("AugmentationDot", new XAttribute("count", dots)));
                if (triplet)
                    el.Add(new XElement("PrimaryTuplet", new XAttribute("num", 3), new XAttribute("den", 2)));
                rhythmsEl.Add(el);
            }
            return id;
        }

        private static Bar CreateRestBar(Bar template)
        {
            return new Bar
            {
                TimeNominator = template.TimeNominator,
                TimeDenominator = template.TimeDenominator,
                BeatsPerMinute = template.BeatsPerMinute,
                Start = template.Start,
                End = template.End
            };
        }

        private static byte[] BuildBinaryStylesheet()
        {
            // Minimal valid BinaryStylesheet: big-endian entry count = 0 (use GP8 defaults)
            return new byte[] { 0, 0, 0, 0 };
        }

        private static byte[] BuildPartConfiguration(Score score)
        {
            using (var ms = new MemoryStream())
            {
                int trackCount = score.Tracks.Count;
                int viewCount = 1 + trackCount; // Multi-track score view + 1 single-track view per track
                WriteInt32BE(ms, viewCount);

                // Multi-track view
                ms.WriteByte(0); // isMultiRest = false
                WriteInt32BE(ms, trackCount);
                for (int i = 0; i < trackCount; ++i)
                    ms.WriteByte(0x03); // StandardNotation (0x01) | Tablature (0x02)

                // Single-track views
                for (int i = 0; i < trackCount; ++i)
                {
                    ms.WriteByte(0); // isMultiRest = false
                    WriteInt32BE(ms, 1);
                    ms.WriteByte(0x03);
                }

                WriteInt32BE(ms, 1); // Active layout: first single track view
                return ms.ToArray();
            }
        }

        private static byte[] BuildLayoutConfiguration(Score score)
        {
            using (var ms = new MemoryStream())
            {
                int trackCount = score.Tracks.Count;
                WriteInt32BE(ms, 4); // 100% zoom
                ms.WriteByte(0x00);  // Page - Vertical
                ms.WriteByte(0x00);  // multiVoiceCursor = false

                // Multi-track view visibility flags
                for (int i = 0; i < trackCount; ++i)
                    ms.WriteByte(0xff);

                // Single-track view visibility flags
                for (int i = 0; i < trackCount; ++i)
                    ms.WriteByte(0xff);

                return ms.ToArray();
            }
        }

        private static void WriteInt32BE(Stream stream, int value)
        {
            stream.WriteByte((byte)((value >> 24) & 0xff));
            stream.WriteByte((byte)((value >> 16) & 0xff));
            stream.WriteByte((byte)((value >> 8) & 0xff));
            stream.WriteByte((byte)(value & 0xff));
        }

        private static void WriteZipEntry(ZipArchive zip, string entryName, byte[] data, CompressionLevel level = CompressionLevel.Optimal)
        {
            var entry = zip.CreateEntry(entryName, level);
            using (var es = entry.Open())
            {
                es.Write(data, 0, data.Length);
            }
        }

        public static string ComputeAssetSha1Uuid(byte[] audioData)
        {
            byte[] hash = SHA1.HashData(audioData);
            string hex = Convert.ToHexString(hash).ToLowerInvariant();
            return $"{hex.Substring(0, 8)}-{hex.Substring(8, 4)}-{hex.Substring(12, 4)}-{hex.Substring(16, 4)}-{hex.Substring(20, 12)}";
        }

        private static byte[] BuildMetaJson(bool hasAudio)
        {
            string json = hasAudio
                ? "{\n    \"hasAudio\": true,\n    \"version\": \"1.0.0\"\n}\n"
                : "{\n    \"hasAudio\": false,\n    \"version\": \"1.0.0\"\n}\n";
            return new UTF8Encoding(false).GetBytes(json);
        }

        private static byte[] BuildPreferencesJson(bool hasAudio)
        {
            string visible = hasAudio ? "true" : "false";
            string json = "{\"tonality\":{\"isActive\":false,\"value\":0},\"tempo\":{\"isActive\":false,\"mode\":\"Constant\",\"constantTempo\":100,\"constantBPM\":100,\"fromTempo\":70,\"toTempo\":100,\"step\":10,\"repeatCount\":1},\"view\":{\"globalViewHeight\":-1,\"globalViewCurrentTrackFocusFactor\":0.5,\"backingTrackVisible\":" + visible + ",\"backingTrackHeight\":240}}";
            return new UTF8Encoding(false).GetBytes(json);
        }

        private static string NormalizeAudioExtension(string ext)
        {
            if (string.IsNullOrWhiteSpace(ext))
                return ".ogg";
            ext = ext.Trim().ToLowerInvariant();
            return ext.StartsWith(".") ? ext : "." + ext;
        }

        private sealed class Utf8StringWriter : StringWriter
        {
            public override Encoding Encoding => new UTF8Encoding(false);
        }
    }
}
