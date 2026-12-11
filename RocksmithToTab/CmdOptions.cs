using System.Collections.Generic;
using CommandLine;
using CommandLine.Text;

namespace RocksmithToTab
{
    class CmdOptions
    {
        [Value(0)]
        public IList<string> InputFiles { get; set; }

        [Option('l', "list", HelpText = "List songs contained in the archive. No conversions are performed.")]
        public bool ListSongs { get; set; }

        [Option('s', "songs", Separator = ',', HelpText = "Comma-separated list of song identifiers to include. (default: all)")]
        public IList<string> Tracks { get; set; }

        [Option('a', "arr", Separator = ',', HelpText = "Comma-separated list of arrangements to include. (default: all)")]
        public IList<string> Arrangements { get; set; }

        [Option('t', "split", HelpText = "Create a separate file for each arrangement.")]
        public bool SplitArrangements { get; set; }

        [Option('d', "diff", Default = 255, HelpText = "Difficulty level. (default: max)")]
        public int DifficultyLevel { get; set; }

        [Option('o', "outdir", Default = "rocksmith_tabs", HelpText = "Path to the directory where tabs should be created.")]
        public string OutputDirectory { get; set; }

        [Option('f', "format", Default = "gp", HelpText = "Output format: 'gp' (GP8), 'gp+a' (GP8 + embedded audio), 'gp5', 'gpx', or 'gpif'.")]
        public string OutputFormat { get; set; }

        [Option('n', "name", Default = "{artist} - {title}", HelpText = "Format of the output file names.")]
        public string FileNameFormat { get; set; }

        [Option('x', "xml", HelpText = "Instead of a psarc archive, supply XML files describing the arrangements.")]
        public bool XmlMode { get; set; }

        [Option('r', "recursive", HelpText = "Also scan all subdirectories of specified directories.")]
        public bool Recursive { get; set; }

        [Option('i', "incremental", HelpText = "Only convert songs which were added since the last run.")]
        public bool Incremental { get; set; }

        [Option("no-smooth-tempo", HelpText = "Disable per-bar BPM jitter smoothing.")]
        public bool NoSmoothTempo { get; set; }

        [Option("tempo-threshold", Default = 4, HelpText = "Minimum BPM change required to emit a tempo marker when smoothing is enabled.")]
        public int TempoThreshold { get; set; }

        [Option("no-rests", HelpText = "Use legacy note-stretching behavior across barlines and gaps.")]
        public bool NoRests { get; set; }

        [Option("no-anchor-fingering", HelpText = "Disable left-hand fingering inference from Rocksmith anchors.")]
        public bool NoAnchorFingering { get; set; }

        public string GetUsage(ParserResult<CmdOptions> result)
        {
            HelpText help = HelpText.AutoBuild(result, h =>
            {
                h.Heading = new HeadingInfo("Rocksmith 2014 Tab Converter");
                h.Copyright = new CopyrightInfo("Holger Frydrych, Tobias Wahl", new int[] { 2014, 2024, 2026 });
                h.AdditionalNewLineAfterOption = true;
                h.AddDashesToOption = true;
                return h;
            }, e => e);
            help.AddPreOptionsLine("\nConvert Rocksmith 2014 tracks to Guitar Pro 8 / 6 / 5 tabs.\n");
            help.AddPreOptionsLine("Usage: RocksmithToTab archive.psarc [-f gp|gp+a|gp5|gpx] [-a bass,lead] [-s song1,song2]");
            help.AddPreOptionsLine("\nYou can also batch process a folder via");
            help.AddPreOptionsLine("  RocksmithToTab path/to/folder [-r] [-i]");
            return help;
        }
    }
}
