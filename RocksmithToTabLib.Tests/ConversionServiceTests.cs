using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using RocksmithToTabLib;
using RocksmithToolkitLib.XML;
using Xunit;

namespace RocksmithToTabLib.Tests
{
    public class ConversionServiceTests
    {
        static ConversionServiceTests()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        [Fact]
        public void ScanPsarcDirectory_HonorsRecursiveFlagAndDeduplicatesPcMac()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"rs2tab-scan-{Guid.NewGuid():N}");
            string subDir = Path.Combine(tempRoot, "sub");
            Directory.CreateDirectory(subDir);

            try
            {
                File.WriteAllBytes(Path.Combine(tempRoot, "songA_p.psarc"), Array.Empty<byte>());
                File.WriteAllBytes(Path.Combine(tempRoot, "songA_m.psarc"), Array.Empty<byte>());
                File.WriteAllBytes(Path.Combine(subDir, "songB_p.psarc"), Array.Empty<byte>());

                var topOnly = ConversionService.ScanPsarcDirectory(tempRoot, recursive: false);
                Assert.Single(topOnly);

                var recursive = ConversionService.ScanPsarcDirectory(tempRoot, recursive: true);
                Assert.Equal(2, recursive.Count);
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
        }

        [Fact]
        public void Convert_IndividualXmlFile_ExportsGp8AndGp5WithoutRocksmithInstall()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"rs2tab-xml-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                string xmlPath = Path.Combine(tempDir, "mysong_lead.xml");
                string outDir = Path.Combine(tempDir, "out");

                // Write minimal valid Song2014 XML
                string xmlContent = @"<?xml version=""1.0"" encoding=""utf-8""?>
<song version=""7"">
  <title>Single File Song</title>
  <arrangement>Lead</arrangement>
  <part>1</part>
  <offset>-1.0</offset>
  <songLength>6.0</songLength>
  <averageTempo>120</averageTempo>
  <tuning string0=""0"" string1=""0"" string2=""0"" string3=""0"" string4=""0"" string5=""0"" />
  <capo>0</capo>
  <artistName>Solo Artist</artistName>
  <artistNameSort>Solo Artist</artistNameSort>
  <albumName>Solo LP</albumName>
  <albumYear>2026</albumYear>
  <arrangementProperties represent=""1"" bonusArr=""0"" standardTuning=""1"" nonStandardChords=""0"" barreChords=""0"" powerChords=""0"" dropDPower=""0"" openChords=""0"" fingerPicking=""0"" pickDirection=""0"" doubleStops=""0"" palmMutes=""0"" harmonics=""0"" pinchHarmonics=""0"" hopo=""0"" tremolo=""0"" slides=""0"" unpitchedSlides=""0"" bends=""0"" tapping=""0"" vibrato=""0"" fretHandMutes=""0"" slapPop=""0"" twoFingerPicking=""0"" fifthsAndOctaves=""0"" syncopation=""0"" bassPick=""0"" sustain=""0"" pathLead=""1"" pathRhythm=""0"" pathBass=""0"" routeMask=""1"" />
  <phrases count=""1"">
    <phrase maxDifficulty=""0"" name=""intro"" />
  </phrases>
  <phraseIterations count=""1"">
    <phraseIteration time=""0.0"" phraseId=""0"" />
  </phraseIterations>
  <chordTemplates count=""0"" />
  <ebeats count=""5"">
    <ebeat time=""0.0"" measure=""0"" />
    <ebeat time=""0.5"" measure=""-1"" />
    <ebeat time=""1.0"" measure=""-1"" />
    <ebeat time=""1.5"" measure=""-1"" />
    <ebeat time=""2.0"" measure=""1"" />
  </ebeats>
  <sections count=""1"">
    <section name=""intro"" number=""1"" startTime=""0.0"" />
  </sections>
  <levels count=""1"">
    <level difficulty=""0"">
      <notes count=""2"">
        <note time=""0.0"" string=""0"" fret=""5"" sustain=""0.4"" slideTo=""-1"" slideUnpitchTo=""-1"" leftHand=""-1"" rightHand=""-1"" />
        <note time=""1.0"" string=""0"" fret=""7"" sustain=""0.4"" slideTo=""-1"" slideUnpitchTo=""-1"" leftHand=""-1"" rightHand=""-1"" />
      </notes>
      <chords count=""0"" />
      <anchors count=""1"">
        <anchor time=""0.0"" fret=""5"" width=""4"" />
      </anchors>
    </level>
  </levels>
</song>";
                File.WriteAllText(xmlPath, xmlContent);

                // Inspect individual file directly
                var catalog = ConversionService.InspectFiles(new[] { xmlPath });
                Assert.Single(catalog);
                Assert.Equal("Single File Song", catalog[0].Song.Title);
                Assert.Equal("Solo Artist", catalog[0].Song.Artist);

                var service = new ConversionService();

                // Export to GP8 (.gp)
                var gpResult = service.Convert(new ExportRequest
                {
                    InputPaths = new List<string> { xmlPath },
                    OutputDirectory = outDir,
                    OutputFormat = "gp"
                });
                Assert.Equal(1, gpResult.FilesWritten);
                Assert.Equal(0, gpResult.Errors);
                string gpFile = gpResult.OutputFiles.Single();
                Assert.EndsWith(".gp", gpFile);
                Assert.True(File.Exists(gpFile));
                using (var zip = ZipFile.OpenRead(gpFile))
                {
                    Assert.NotNull(zip.GetEntry("Content/score.gpif"));
                }

                // Export to GP5 (.gp5)
                var gp5Result = service.Convert(new ExportRequest
                {
                    InputPaths = new List<string> { xmlPath },
                    OutputDirectory = outDir,
                    OutputFormat = "gp5"
                });
                Assert.Equal(1, gp5Result.FilesWritten);
                Assert.Equal(0, gp5Result.Errors);
                Assert.EndsWith(".gp5", gp5Result.OutputFiles.Single());
                Assert.True(new FileInfo(gp5Result.OutputFiles.Single()).Length > 200);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
