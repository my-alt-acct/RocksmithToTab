using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using CommandLine;
using RocksmithToTabLib;

namespace RocksmithToTab
{
    class Program
    {
        static void Main(string[] args)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

            var result = Parser.Default.ParseArguments<CmdOptions>(args);
            if (result.Tag != ParserResultType.Parsed)
                return;

            var options = result.Value;
            if (options == null || options.InputFiles == null || options.InputFiles.Count == 0)
            {
                Console.Write(new CmdOptions().GetUsage(result));
                return;
            }

            if (options.ListSongs)
            {
                var files = ConversionService.ResolveInputFiles(options.InputFiles, options.Recursive, options.XmlMode);
                var catalog = ConversionService.InspectFiles(files, msg => Console.WriteLine(msg));
                foreach (var entry in catalog)
                {
                    var s = entry.Song;
                    Console.WriteLine("[{0}] {1} - {2}  ({3}, {4})   {{{5}}}",
                        s.Identifier, s.Artist, s.Title, s.Album, s.Year,
                        string.Join(", ", s.Arrangements));
                }
                return;
            }

            var request = new ExportRequest
            {
                InputPaths = options.InputFiles.ToList(),
                OutputDirectory = options.OutputDirectory,
                OutputFormat = options.OutputFormat,
                FileNameFormat = options.FileNameFormat,
                DifficultyLevel = options.DifficultyLevel,
                SplitArrangements = options.SplitArrangements,
                XmlMode = options.XmlMode,
                Recursive = options.Recursive,
                Incremental = options.Incremental,
                SelectedSongIds = options.Tracks != null && options.Tracks.Count > 0
                    ? new HashSet<string>(options.Tracks, StringComparer.OrdinalIgnoreCase)
                    : null,
                SelectedArrangements = options.Arrangements != null && options.Arrangements.Count > 0
                    ? new HashSet<string>(options.Arrangements, StringComparer.OrdinalIgnoreCase)
                    : null,
                ConversionOptions = new ConversionOptions
                {
                    SmoothTempo = !options.NoSmoothTempo,
                    TempoChangeThresholdBpm = options.TempoThreshold,
                    PreserveRests = !options.NoRests,
                    InferFingeringFromAnchors = !options.NoAnchorFingering
                }
            };

            var service = new ConversionService();
            var progress = new SyncProgress(p =>
            {
                if (!string.IsNullOrEmpty(p.Message))
                    Console.WriteLine(p.Message);
            });

            var convResult = service.Convert(request, progress);
            if (convResult.FilesWritten == 0 && convResult.Errors == 0)
            {
                Console.WriteLine("All files up to date. Nothing to do :)");
            }
            else
            {
                Console.WriteLine($"Done. {convResult.FilesWritten} file(s) written, {convResult.Errors} error(s).");
            }
        }

        private sealed class SyncProgress : IProgress<ConversionProgress>
        {
            private readonly Action<ConversionProgress> _callback;
            public SyncProgress(Action<ConversionProgress> callback) => _callback = callback;
            public void Report(ConversionProgress value) => _callback(value);
        }
    }
}
