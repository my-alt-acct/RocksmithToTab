using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using RocksmithToolkitLib.XML;

namespace RocksmithToTabLib
{
    public class ExportRequest
    {
        public IList<string> InputPaths { get; set; } = new List<string>();
        public string OutputDirectory { get; set; } = "rocksmith_tabs";
        public string OutputFormat { get; set; } = "gp";
        public string FileNameFormat { get; set; } = "{artist} - {title}";
        public int DifficultyLevel { get; set; } = 255;
        public bool SplitArrangements { get; set; }
        public bool XmlMode { get; set; }
        public bool Recursive { get; set; }
        public bool Incremental { get; set; }
        public ISet<string> SelectedSongIds { get; set; }
        public ISet<string> SelectedArrangements { get; set; }
        public ConversionOptions ConversionOptions { get; set; } = ConversionOptions.Default;
    }

    public class CatalogSongEntry
    {
        public string SourceFile { get; set; }
        public string ArchiveName { get; set; }
        public bool IsXml { get; set; }
        public SongInfo Song { get; set; }
        public ToolkitInfo ToolkitInfo { get; set; }
    }

    public class ConversionProgress
    {
        public int ArchiveIndex { get; set; }
        public int ArchiveCount { get; set; }
        public int SongIndex { get; set; }
        public int SongCount { get; set; }
        public string CurrentLabel { get; set; }
        public string Message { get; set; }
    }

    public class ConversionResult
    {
        public int FilesWritten { get; set; }
        public int Errors { get; set; }
        public bool Canceled { get; set; }
        public List<string> OutputFiles { get; } = new List<string>();
    }

    /// <summary>
    /// Shared in-process conversion orchestration used by both the CLI and Avalonia GUI.
    /// Supports individual .psarc / .xml files, folder scans, song/arrangement selection,
    /// GP8 (.gp) and GP8 with embedded audio (.gp / format "gp+a"), GP5, GPX, and GPIF.
    /// </summary>
    public class ConversionService
    {
        private readonly Gp8Exporter _gp8Exporter = new Gp8Exporter();
        private readonly GpxExporter _gpxExporter = new GpxExporter();
        private readonly GP5File _gp5Exporter = new GP5File();

        public static string NormalizeOutputFormat(string outputFormat)
        {
            if (string.IsNullOrWhiteSpace(outputFormat))
                return "gp";
            return outputFormat.Trim().ToLowerInvariant();
        }

        public static string GetFileExtensionForFormat(string outputFormat)
        {
            string norm = NormalizeOutputFormat(outputFormat);
            return norm switch
            {
                "gp+a" => "gp",
                "gp8" => "gp",
                "gp8+a" => "gp",
                "gp" => "gp",
                "gp5" => "gp5",
                "gpif" => "gpif",
                _ => "gpx"
            };
        }

        public static bool IncludesEmbeddedAudio(string outputFormat)
        {
            string norm = NormalizeOutputFormat(outputFormat);
            return norm == "gp+a" || norm == "gp8+a";
        }

        public static List<string> ResolveInputFiles(IEnumerable<string> inputPaths, bool recursive, bool xmlMode)
        {
            var resolved = new List<string>();
            if (inputPaths == null)
                return resolved;

            foreach (var raw in inputPaths)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                if (Directory.Exists(raw))
                {
                    if (xmlMode)
                    {
                        var so = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                        resolved.AddRange(Directory.EnumerateFiles(raw, "*.xml", so));
                    }
                    else
                    {
                        resolved.AddRange(ScanPsarcDirectory(raw, recursive));
                    }
                }
                else if (File.Exists(raw))
                {
                    resolved.Add(raw);
                }
                else
                {
                    resolved.AddRange(SimpleGlob(raw));
                }
            }

            return resolved.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static List<string> ScanPsarcDirectory(string path, bool recursive)
        {
            SearchOption so = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            var inputFiles = Directory.EnumerateFiles(path, "*.psarc", so).ToList();

            // Deduplicate _p (PC) and _m (Mac) copies of the same DLC archive
            var baseNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = new List<string>();
            foreach (var file in inputFiles)
            {
                var dir = Path.GetDirectoryName(file) ?? string.Empty;
                var baseName = Path.Combine(dir, Path.GetFileNameWithoutExtension(file));
                if (baseName.Length > 2)
                {
                    var lastTwo = baseName.Substring(baseName.Length - 2);
                    if (lastTwo.Equals("_m", StringComparison.OrdinalIgnoreCase) ||
                        lastTwo.Equals("_p", StringComparison.OrdinalIgnoreCase))
                    {
                        baseName = baseName.Substring(0, baseName.Length - 2);
                    }
                }
                if (baseNames.Add(baseName))
                {
                    files.Add(file);
                }
            }

            return files;
        }

        public static string[] SimpleGlob(string path)
        {
            string directory = Path.GetDirectoryName(path);
            string filePattern = Path.GetFileName(path);

            if (string.IsNullOrEmpty(directory))
                directory = Directory.GetCurrentDirectory();

            if (!Directory.Exists(directory) || string.IsNullOrEmpty(filePattern))
                return Array.Empty<string>();

            return Directory.GetFiles(directory, filePattern);
        }

        public static List<CatalogSongEntry> InspectFiles(
            IEnumerable<string> files,
            Action<string> log = null,
            CancellationToken ct = default)
        {
            var catalog = new List<CatalogSongEntry>();
            if (files == null)
                return catalog;

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(file))
                    continue;

                string ext = Path.GetExtension(file);
                if (ext.Equals(".xml", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var arr = Song2014.LoadFromFile(file);
                        string baseName = Path.GetFileNameWithoutExtension(file);
                        var parts = baseName.Split('_');
                        string id = parts.First();
                        string arrName = parts.Length >= 2 ? parts.Last() : (arr.Arrangement ?? "lead").ToLowerInvariant();
                        catalog.Add(new CatalogSongEntry
                        {
                            SourceFile = file,
                            ArchiveName = baseName,
                            IsXml = true,
                            Song = new SongInfo
                            {
                                Identifier = id,
                                Title = arr.Title ?? baseName,
                                Artist = arr.ArtistName ?? "Unknown Artist",
                                ArtistSort = arr.ArtistNameSort ?? arr.ArtistName ?? "Unknown Artist",
                                Album = arr.AlbumName ?? string.Empty,
                                Year = arr.AlbumYear ?? string.Empty,
                                Arrangements = new List<string> { arrName }
                            }
                        });
                    }
                    catch (Exception ex)
                    {
                        log?.Invoke($"Failed to inspect XML '{Path.GetFileName(file)}': {ex.Message}");
                    }
                }
                else if (ext.Equals(".psarc", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        using (var browser = new PsarcBrowser(file))
                        {
                            var songs = browser.GetSongList();
                            var toolkit = browser.GetToolkitInfo();
                            string archiveName = Path.GetFileNameWithoutExtension(file);
                            foreach (var song in songs)
                            {
                                catalog.Add(new CatalogSongEntry
                                {
                                    SourceFile = file,
                                    ArchiveName = archiveName,
                                    IsXml = false,
                                    Song = song,
                                    ToolkitInfo = toolkit
                                });
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        log?.Invoke($"Failed to inspect '{Path.GetFileName(file)}': {ex.Message}");
                    }
                }
            }

            return catalog;
        }

        public ConversionResult Convert(
            ExportRequest request,
            IProgress<ConversionProgress> progress = null,
            CancellationToken ct = default)
        {
            var result = new ConversionResult();
            string format = NormalizeOutputFormat(request.OutputFormat);
            var inputFiles = ResolveInputFiles(request.InputPaths, request.Recursive, request.XmlMode);

            Directory.CreateDirectory(request.OutputDirectory);

            // Partition into XML vs PSARC so individual mixed files also work seamlessly
            var xmlFiles = request.XmlMode
                ? inputFiles
                : inputFiles.Where(f => Path.GetExtension(f).Equals(".xml", StringComparison.OrdinalIgnoreCase)).ToList();
            var psarcFiles = request.XmlMode
                ? new List<string>()
                : inputFiles.Where(f => Path.GetExtension(f).Equals(".psarc", StringComparison.OrdinalIgnoreCase)).ToList();

            if (request.Incremental && psarcFiles.Count > 0)
            {
                psarcFiles = FilterOldFiles(psarcFiles, request.OutputDirectory, format);
            }

            int totalFiles = psarcFiles.Count + (xmlFiles.Count > 0 ? 1 : 0);

            for (int i = 0; i < psarcFiles.Count; ++i)
            {
                if (ct.IsCancellationRequested)
                {
                    result.Canceled = true;
                    return result;
                }

                string psarcFile = psarcFiles[i];
                string fileName = Path.GetFileName(psarcFile);
                Report(progress, i + 1, totalFiles, 0, 1, $"Converting {fileName}",
                    $"[{i + 1}/{totalFiles}] Opening archive {fileName} ...");

                try
                {
                    ExportPsarc(psarcFile, request, format, i + 1, totalFiles, result, progress, ct);
                }
                catch (OperationCanceledException)
                {
                    result.Canceled = true;
                    return result;
                }
                catch (Exception ex)
                {
                    result.Errors++;
                    Report(progress, i + 1, totalFiles, 1, 1, $"Error in {fileName}",
                        $"  Error processing '{fileName}': {ex.Message}");
                }
            }

            if (xmlFiles.Count > 0)
            {
                if (ct.IsCancellationRequested)
                {
                    result.Canceled = true;
                    return result;
                }
                ExportXmlFiles(xmlFiles, request, format, totalFiles, result, progress, ct);
            }

            if (psarcFiles.Count > 0 && result.FilesWritten > 0 && !result.Canceled)
            {
                try
                {
                    string tsPath = GetTimestampPath(request.OutputDirectory, format);
                    File.WriteAllText(tsPath, DateTime.UtcNow.ToString("O"));
                }
                catch
                {
                    // Ignore timestamp write issues
                }
            }

            return result;
        }

        private void ExportPsarc(
            string psarcFile,
            ExportRequest request,
            string format,
            int archiveIdx,
            int archiveCount,
            ConversionResult result,
            IProgress<ConversionProgress> progress,
            CancellationToken ct)
        {
            string archiveName = Path.GetFileNameWithoutExtension(psarcFile);
            bool wantAudio = IncludesEmbeddedAudio(format);

            using (var browser = new PsarcBrowser(psarcFile))
            {
                var songList = browser.GetSongList();
                var toolkitInfo = browser.GetToolkitInfo();
                bool isSingleSongArchive = songList.Count == 1;

                var toConvert = new List<SongInfo>();
                if (request.SelectedSongIds == null || request.SelectedSongIds.Count == 0)
                {
                    toConvert.AddRange(songList);
                }
                else
                {
                    foreach (var s in songList)
                    {
                        if (request.SelectedSongIds.Contains(s.Identifier))
                            toConvert.Add(s);
                    }
                }

                for (int sIdx = 0; sIdx < toConvert.Count; ++sIdx)
                {
                    ct.ThrowIfCancellationRequested();

                    var song = toConvert[sIdx];
                    var score = new Score();
                    var arrangements = song.Arrangements.ToList();
                    if (request.SelectedArrangements != null && request.SelectedArrangements.Count > 0)
                    {
                        arrangements = arrangements
                            .Where(a => request.SelectedArrangements.Any(sel =>
                                a.Equals(sel, StringComparison.OrdinalIgnoreCase) ||
                                a.StartsWith(sel, StringComparison.OrdinalIgnoreCase)))
                            .ToList();
                    }

                    if (arrangements.Count == 0)
                        continue;

                    Report(progress, archiveIdx, archiveCount, sIdx + 1, toConvert.Count,
                        $"{song.Artist} - {song.Title}",
                        $"({sIdx + 1}/{toConvert.Count}) Converting song {song.Identifier} ({song.Artist} - {song.Title}) ...");

                    double? songOffsetSeconds = null;

                    foreach (var arr in arrangements)
                    {
                        ct.ThrowIfCancellationRequested();
                        Song2014 arrangement = null;
                        try
                        {
                            arrangement = browser.GetArrangement(song.Identifier, arr);
                        }
                        catch (Exception ex)
                        {
                            result.Errors++;
                            Report(progress, archiveIdx, archiveCount, sIdx + 1, toConvert.Count,
                                $"{song.Artist} - {song.Title}",
                                $"  Could not parse arrangement {arr} for {song.Identifier}: {ex.Message}");
                            continue;
                        }

                        if (arrangement == null)
                        {
                            Report(progress, archiveIdx, archiveCount, sIdx + 1, toConvert.Count,
                                $"{song.Artist} - {song.Title}",
                                $"  Failed to load arrangement {arr}");
                            continue;
                        }

                        if (arrangement.ArrangementProperties != null && arrangement.ArrangementProperties.Metronome == 1)
                        {
                            if (request.SelectedArrangements == null || request.SelectedArrangements.Count == 0)
                            {
                                Report(progress, archiveIdx, archiveCount, sIdx + 1, toConvert.Count,
                                    $"{song.Artist} - {song.Title}",
                                    $"  Arrangement {arr} is a metronome track, skipping.");
                                continue;
                            }
                        }

                        if (!songOffsetSeconds.HasValue)
                            songOffsetSeconds = arrangement.Offset;

                        PopulateScoreTrack(score, arrangement, arr, request.DifficultyLevel, request.ConversionOptions, psarcFile, toolkitInfo);

                        if (request.SplitArrangements)
                        {
                            BackingAudioTrack backingAudio = wantAudio
                                ? TryExtractAudio(browser, song.Identifier, songOffsetSeconds.Value, isSingleSongArchive, progress, archiveIdx, archiveCount, sIdx + 1, toConvert.Count)
                                : null;

                            string baseFileName = ConstructFileName(request.FileNameFormat, score, song.Identifier, archiveName, toolkitInfo);
                            baseFileName = CleanFileName($"{baseFileName} ({arr})");
                            SaveAndRecord(score, baseFileName, request.OutputDirectory, format, backingAudio, result, progress, archiveIdx, archiveCount, sIdx + 1, toConvert.Count);
                            score.Tracks.Clear();
                        }
                    }

                    if (!request.SplitArrangements && score.Tracks.Count > 0)
                    {
                        score.SortTracks();
                        BackingAudioTrack backingAudio = wantAudio
                            ? TryExtractAudio(browser, song.Identifier, songOffsetSeconds ?? 0.0, isSingleSongArchive, progress, archiveIdx, archiveCount, sIdx + 1, toConvert.Count)
                            : null;

                        string baseFileName = CleanFileName(
                            ConstructFileName(request.FileNameFormat, score, song.Identifier, archiveName, toolkitInfo));
                        SaveAndRecord(score, baseFileName, request.OutputDirectory, format, backingAudio, result, progress, archiveIdx, archiveCount, sIdx + 1, toConvert.Count);
                    }
                }
            }
        }

        private void ExportXmlFiles(
            List<string> xmlFiles,
            ExportRequest request,
            string format,
            int totalFiles,
            ConversionResult result,
            IProgress<ConversionProgress> progress,
            CancellationToken ct)
        {
            var score = new Score();
            string identifier = "none";

            for (int i = 0; i < xmlFiles.Count; ++i)
            {
                ct.ThrowIfCancellationRequested();
                string xmlFile = xmlFiles[i];
                Report(progress, totalFiles, totalFiles, i + 1, xmlFiles.Count,
                    Path.GetFileName(xmlFile), $"Processing XML {Path.GetFileName(xmlFile)} ...");

                Song2014 arrangement = null;
                try
                {
                    arrangement = Song2014.LoadFromFile(xmlFile);
                }
                catch (Exception ex)
                {
                    result.Errors++;
                    Report(progress, totalFiles, totalFiles, i + 1, xmlFiles.Count,
                        Path.GetFileName(xmlFile), $"  Failed to parse XML '{xmlFile}': {ex.Message}");
                    continue;
                }

                if (arrangement == null)
                    continue;

                string baseName = Path.GetFileNameWithoutExtension(xmlFile);
                var parts = baseName.Split('_');
                string arr = parts.Length >= 2 ? parts.Last() : (arrangement.Arrangement ?? "lead").ToLowerInvariant();
                identifier = parts.First();

                PopulateScoreTrack(score, arrangement, arr, request.DifficultyLevel, request.ConversionOptions, xmlFile, null);

                if (request.SplitArrangements)
                {
                    string outName = CleanFileName(ConstructFileName(request.FileNameFormat, score, identifier, identifier, null)) + $" ({arr})";
                    SaveAndRecord(score, outName, request.OutputDirectory, format, null, result, progress, totalFiles, totalFiles, i + 1, xmlFiles.Count);
                    score.Tracks.Clear();
                }
            }

            if (!request.SplitArrangements && score.Tracks.Count > 0)
            {
                score.SortTracks();
                string outName = CleanFileName(ConstructFileName(request.FileNameFormat, score, identifier, identifier, null));
                SaveAndRecord(score, outName, request.OutputDirectory, format, null, result, progress, totalFiles, totalFiles, xmlFiles.Count, xmlFiles.Count);
            }
        }

        private static BackingAudioTrack TryExtractAudio(
            PsarcBrowser browser,
            string songId,
            double songOffset,
            bool isSingleSongArchive,
            IProgress<ConversionProgress> progress,
            int archiveIdx,
            int archiveCount,
            int songIdx,
            int songCount)
        {
            try
            {
                var audio = browser.GetBackingAudio(songId, songOffset, isSingleSongArchive);
                if (audio == null)
                {
                    Report(progress, archiveIdx, archiveCount, songIdx, songCount, songId,
                        $"  No matching WEM audio found for {songId}; exporting GP8 without backing audio.");
                }
                else
                {
                    Report(progress, archiveIdx, archiveCount, songIdx, songCount, songId,
                        $"  Embedded backing audio ({audio.AudioData.Length / 1024} KB OGG, offset {songOffset:0.###}s).");
                }
                return audio;
            }
            catch (Exception ex)
            {
                Report(progress, archiveIdx, archiveCount, songIdx, songCount, songId,
                    $"  Warning: Failed to decode WEM audio for {songId} ({ex.Message}); exporting GP8 without audio.");
                return null;
            }
        }

        private static void PopulateScoreTrack(
            Score score,
            Song2014 arrangement,
            string identifier,
            int difficulty,
            ConversionOptions options,
            string originalFile,
            ToolkitInfo toolkitInfo)
        {
            var track = Converter.ConvertArrangement(arrangement, identifier, difficulty, options);
            score.Tracks.Add(track);
            score.Title = arrangement.Title;
            score.Artist = arrangement.ArtistName;
            score.ArtistSort = arrangement.ArtistNameSort;
            score.Album = arrangement.AlbumName;
            score.Year = arrangement.AlbumYear;
            score.Comments = new List<string>
            {
                "Generated by RocksmithToTab v" + VersionInfo.VERSION,
                "Created from archive: " + Path.GetFileName(originalFile)
            };
            if (toolkitInfo != null && !string.IsNullOrEmpty(toolkitInfo.PackageAuthor))
            {
                score.Comments.Add("CDLC author:  " + toolkitInfo.PackageAuthor);
                score.Tabber = toolkitInfo.PackageAuthor;
            }
            if (toolkitInfo != null && !string.IsNullOrEmpty(toolkitInfo.PackageVersion))
            {
                score.Comments.Add("CDLC version: " + toolkitInfo.PackageVersion);
            }
        }

        private void SaveAndRecord(
            Score score,
            string baseFileName,
            string outputDirectory,
            string outputFormat,
            BackingAudioTrack backingAudio,
            ConversionResult result,
            IProgress<ConversionProgress> progress,
            int archiveIdx,
            int archiveCount,
            int songIdx,
            int songCount)
        {
            string ext = GetFileExtensionForFormat(outputFormat);
            string basePath = Path.Combine(outputDirectory, baseFileName);
            string outputPath = $"{basePath}.{ext}";
            try
            {
                string dir = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                string norm = NormalizeOutputFormat(outputFormat);
                if (norm == "gp" || norm == "gp+a" || norm == "gp8" || norm == "gp8+a")
                {
                    _gp8Exporter.ExportGp(score, outputPath, backingAudio);
                }
                else if (norm == "gp5")
                {
                    _gp5Exporter.ExportScore(score, outputPath);
                }
                else if (norm == "gpif")
                {
                    _gpxExporter.ExportGpif(score, outputPath);
                }
                else
                {
                    _gpxExporter.ExportGPX(score, outputPath);
                }

                result.FilesWritten++;
                result.OutputFiles.Add(outputPath);
                Report(progress, archiveIdx, archiveCount, songIdx, songCount, baseFileName,
                    $"  Saved {outputPath}");
            }
            catch (Exception ex)
            {
                result.Errors++;
                Report(progress, archiveIdx, archiveCount, songIdx, songCount, baseFileName,
                    $"  Failed to save {outputPath}: {ex.Message}");
            }
        }

        private static List<string> FilterOldFiles(List<string> inputFiles, string outputPath, string outputFormat)
        {
            string timestampPath = GetTimestampPath(outputPath, outputFormat);
            var tsInfo = new FileInfo(timestampPath);
            if (!tsInfo.Exists)
                return inputFiles;
            var timestamp = tsInfo.LastWriteTimeUtc;

            var files = new List<string>();
            foreach (var file in inputFiles)
            {
                var info = new FileInfo(file);
                var modified = info.LastWriteTimeUtc;
                if (info.CreationTimeUtc > modified)
                    modified = info.CreationTimeUtc;
                if (modified > timestamp)
                    files.Add(file);
            }
            return files;
        }

        public static string GetTimestampPath(string outputDirectory, string outputFormat)
        {
            string safeFmt = NormalizeOutputFormat(outputFormat).Replace("+", "_plus_");
            return Path.Combine(outputDirectory, $".rs2tab.{safeFmt}.timestamp");
        }

        public static string ConstructFileName(string template, Score score, string identifier, string archive, ToolkitInfo toolkitInfo)
        {
            var attributes = new Dictionary<string, string>
            {
                ["title"] = score.Title ?? identifier ?? "Unknown",
                ["artist"] = score.Artist ?? "Unknown",
                ["artist_sort"] = score.ArtistSort ?? score.Artist ?? "Unknown",
                ["album"] = score.Album ?? string.Empty,
                ["year"] = score.Year ?? string.Empty,
                ["tabber"] = score.Tabber ?? string.Empty,
                ["identifier"] = identifier ?? string.Empty,
                ["archive"] = archive ?? string.Empty,
                ["toolkit"] = (toolkitInfo != null && !string.IsNullOrEmpty(toolkitInfo.ToolkitVersion)) ? toolkitInfo.ToolkitVersion : "none",
                ["version"] = (toolkitInfo != null && !string.IsNullOrEmpty(toolkitInfo.PackageVersion)) ? toolkitInfo.PackageVersion : "1.0"
            };

            string output = string.IsNullOrWhiteSpace(template) ? "{artist} - {title}" : template;
            foreach (var kvp in attributes)
                output = output.Replace("{" + kvp.Key + "}", kvp.Value ?? string.Empty);

            return output;
        }

        public static string CleanFileName(string fileName)
        {
            var invalidChars = Path.GetInvalidFileNameChars().Where(x => x != Path.DirectorySeparatorChar).ToHashSet();
            var cleaned = fileName.Where(x => !invalidChars.Contains(x)).ToArray();
            return new string(cleaned).Trim();
        }

        private static void Report(
            IProgress<ConversionProgress> progress,
            int archiveIdx, int archiveCount, int songIdx, int songCount,
            string label, string message)
        {
            progress?.Report(new ConversionProgress
            {
                ArchiveIndex = archiveIdx,
                ArchiveCount = archiveCount,
                SongIndex = songIdx,
                SongCount = songCount,
                CurrentLabel = label,
                Message = message
            });
        }
    }
}
