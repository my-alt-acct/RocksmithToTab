using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using RocksmithToTabLib;
using RocksmithToolkitLib.XML;
using Xunit;

namespace RocksmithToTabLib.Tests
{
    public class PsarcAndGp5Tests
    {
        private static void WriteBE32(Stream s, uint v)
        {
            s.WriteByte((byte)((v >> 24) & 0xFF));
            s.WriteByte((byte)((v >> 16) & 0xFF));
            s.WriteByte((byte)((v >> 8) & 0xFF));
            s.WriteByte((byte)(v & 0xFF));
        }

        private static void WriteBE16(Stream s, ushort v)
        {
            s.WriteByte((byte)((v >> 8) & 0xFF));
            s.WriteByte((byte)(v & 0xFF));
        }

        private static void WriteBE40(Stream s, ulong v)
        {
            s.WriteByte((byte)((v >> 32) & 0xFF));
            s.WriteByte((byte)((v >> 24) & 0xFF));
            s.WriteByte((byte)((v >> 16) & 0xFF));
            s.WriteByte((byte)((v >> 8) & 0xFF));
            s.WriteByte((byte)(v & 0xFF));
        }

        private static byte[] BuildSyntheticPsarc(params (string Name, ulong UncompressedLength, List<(ushort ZLen, byte[] Chunk)> Blocks)[] files)
        {
            const uint blockSize = 65536;
            string namesText = string.Join("\n", Array.ConvertAll(files, f => f.Name));
            byte[] namesBytes = Encoding.ASCII.GetBytes(namesText);

            var allEntries = new List<(ulong Len, List<(ushort ZLen, byte[] Chunk)> Blocks)>
            {
                ((ulong)namesBytes.Length, new List<(ushort, byte[])> { ((ushort)namesBytes.Length, namesBytes) })
            };
            foreach (var f in files)
                allEntries.Add((f.UncompressedLength, f.Blocks));

            uint numFiles = (uint)allEntries.Count;
            var zLengths = new List<ushort>();
            var zIndices = new uint[numFiles];
            for (int i = 0; i < allEntries.Count; i++)
            {
                zIndices[i] = (uint)zLengths.Count;
                foreach (var b in allEntries[i].Blocks)
                    zLengths.Add(b.ZLen);
            }

            uint totalTocSize = 32 + numFiles * 30 + (uint)zLengths.Count * 2;
            var offsets = new ulong[numFiles];
            ulong curOffset = totalTocSize;
            for (int i = 0; i < allEntries.Count; i++)
            {
                offsets[i] = curOffset;
                foreach (var b in allEntries[i].Blocks)
                    curOffset += (ulong)b.Chunk.Length;
            }

            using (var ms = new MemoryStream())
            {
                // Header
                WriteBE32(ms, 0x50534152); // PSAR
                WriteBE32(ms, 0x00010004); // v1.4
                WriteBE32(ms, 0x7A6C6962); // zlib
                WriteBE32(ms, totalTocSize);
                WriteBE32(ms, 30);
                WriteBE32(ms, numFiles);
                WriteBE32(ms, blockSize);
                WriteBE32(ms, 0); // unencrypted TOC

                // TOC entries
                byte[] zeroMd5 = new byte[16];
                for (int i = 0; i < allEntries.Count; i++)
                {
                    ms.Write(zeroMd5, 0, 16);
                    WriteBE32(ms, zIndices[i]);
                    WriteBE40(ms, allEntries[i].Len);
                    WriteBE40(ms, offsets[i]);
                }

                // zLengths table (2 bytes each for 65536 blockSize)
                foreach (ushort zl in zLengths)
                    WriteBE16(ms, zl);

                // Block payloads
                foreach (var e in allEntries)
                {
                    foreach (var b in e.Blocks)
                        ms.Write(b.Chunk, 0, b.Chunk.Length);
                }

                return ms.ToArray();
            }
        }

        [Theory]
        [InlineData(0x38, 0xEA)] // 0x38EA % 31 == 0 (observed in real ODLC encrypted SNG tail)
        [InlineData(0x58, 0x28)] // 0x5828 % 31 == 0 (observed in real ODLC encrypted SNG tail)
        [InlineData(0x78, 0x9C)] // standard zlib header prefix inside raw uncompressed tail
        public void PsarcOpenStream_UncompressedFinalBlockWithZlibLikePrefix_ReturnsRawBytesVerbatim(byte b0, byte b1)
        {
            byte[] payload = new byte[256];
            payload[0] = b0;
            payload[1] = b1;
            for (int i = 2; i < payload.Length; i++)
                payload[i] = (byte)((i * 37) & 0xFF);

            byte[] archive = BuildSyntheticPsarc(
                ("songs/bin/generic/test_lead.sng", (ulong)payload.Length,
                    new List<(ushort, byte[])> { ((ushort)payload.Length, payload) }));

            using (var ms = new MemoryStream(archive))
            using (var psarc = new PSARC())
            {
                psarc.Read(ms);
                var entry = Assert.Single(psarc.Entries);
                Assert.Equal("songs/bin/generic/test_lead.sng", entry.Name);

                using (var extracted = (MemoryStream)entry.Data.OpenStream())
                {
                    Assert.Equal(payload, extracted.ToArray());
                }
            }
        }

        [Fact]
        public void PsarcOpenStream_ValidCompressedBlock_InflatesToExactPayload()
        {
            byte[] plain = new byte[4096];
            for (int i = 0; i < plain.Length; i++)
                plain[i] = (byte)(i % 29);

            byte[] compressed;
            using (var cms = new MemoryStream())
            {
                using (var zs = new ZLibStream(cms, CompressionLevel.Optimal, leaveOpen: true))
                    zs.Write(plain, 0, plain.Length);
                compressed = cms.ToArray();
            }
            Assert.True(compressed.Length < plain.Length);

            byte[] archive = BuildSyntheticPsarc(
                ("songs/arr/test.json", (ulong)plain.Length,
                    new List<(ushort, byte[])> { ((ushort)compressed.Length, compressed) }));

            using (var ms = new MemoryStream(archive))
            using (var psarc = new PSARC())
            {
                psarc.Read(ms);
                var entry = Assert.Single(psarc.Entries);
                using (var extracted = (MemoryStream)entry.Data.OpenStream())
                {
                    Assert.Equal(plain, extracted.ToArray());
                }
            }
        }

        [Fact]
        public void PsarcOpenStream_CorruptCompressedBlock_ThrowsInvalidDataExceptionWithoutOverrun()
        {
            byte[] plain = new byte[4096];
            for (int i = 0; i < plain.Length; i++)
                plain[i] = (byte)((i * 7) % 53);

            byte[] compressed;
            using (var cms = new MemoryStream())
            {
                using (var zs = new ZLibStream(cms, CompressionLevel.Optimal, leaveOpen: true))
                    zs.Write(plain, 0, plain.Length);
                compressed = cms.ToArray();
            }
            // Corrupt the Adler-32 trailer on disk
            compressed[compressed.Length - 1] ^= 0xFF;

            byte[] archive = BuildSyntheticPsarc(
                ("audio/windows/corrupt.wem", (ulong)plain.Length,
                    new List<(ushort, byte[])> { ((ushort)compressed.Length, compressed) }));

            using (var ms = new MemoryStream(archive))
            using (var psarc = new PSARC())
            {
                psarc.Read(ms);
                var entry = Assert.Single(psarc.Entries);
                Assert.Throws<InvalidDataException>(() => entry.Data.OpenStream());
            }
        }

        [Fact]
        public void PsarcOpenStream_CompressedBlockWhoseSizeEqualsUncompressedLength_StillInflates()
        {
            // Find a small payload whose Optimal zlib output equals its own length (real edge case
            // observed in RS1 compatibility DLC archives where zLen == remaining).
            byte[] plain = null;
            byte[] compressed = null;
            for (int len = 10; len <= 128 && plain == null; len++)
            {
                // Mix repeated + distinct bytes to hit compressed.Length == len
                for (int repeat = 0; repeat <= len; repeat++)
                {
                    var candidate = new byte[len];
                    for (int i = 0; i < len; i++)
                        candidate[i] = i < repeat ? (byte)'A' : (byte)(33 + ((i * 17) % 90));

                    using (var cms = new MemoryStream())
                    {
                        using (var zs = new ZLibStream(cms, CompressionLevel.Optimal, leaveOpen: true))
                            zs.Write(candidate, 0, candidate.Length);
                        var c = cms.ToArray();
                        if (c.Length == candidate.Length)
                        {
                            plain = candidate;
                            compressed = c;
                            break;
                        }
                    }
                }
            }

            Assert.NotNull(plain);
            Assert.Equal(plain.Length, compressed.Length);

            byte[] archive = BuildSyntheticPsarc(
                ("manifests/edge_same_len.json", (ulong)plain.Length,
                    new List<(ushort, byte[])> { ((ushort)compressed.Length, compressed) }));

            using (var ms = new MemoryStream(archive))
            using (var psarc = new PSARC())
            {
                psarc.Read(ms);
                var entry = Assert.Single(psarc.Entries);
                using (var extracted = (MemoryStream)entry.Data.OpenStream())
                {
                    Assert.Equal(plain, extracted.ToArray());
                }
            }
        }

        [Fact]
        public void Gp5ExportScore_ToStream_LeavesCallerStreamOpen()
        {
            var song = new Song2014
            {
                Title = "GP5 Stream Test",
                ArtistName = "Test Artist",
                ArtistNameSort = "Test Artist",
                AlbumName = "Test Album",
                AlbumYear = "2026",
                Arrangement = "Lead",
                AverageTempo = 120f,
                Offset = 0f,
                SongLength = 4.0f,
                Tuning = new TuningStrings(),
                ArrangementProperties = new SongArrangementProperties2014 { PathLead = 1 },
                Sections = new[] { new SongSection { Name = "intro", Number = 1, StartTime = 0.0f } },
                Phrases = new[] { new SongPhrase { Name = "p0", MaxDifficulty = 0 } },
                PhraseIterations = new[] { new SongPhraseIteration2014 { PhraseId = 0, Time = 0.0f } },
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
                        Notes = new[] { new SongNote2014 { Time = 0.0f, String = 0, Fret = 5, Sustain = 0.5f } }
                    }
                }
            };

            var score = new Score
            {
                Title = song.Title,
                Artist = song.ArtistName,
                Album = song.AlbumName,
                Year = song.AlbumYear
            };
            score.Tracks.Add(Converter.ConvertArrangement(song, "lead", 255));

            var gp5 = new GP5File();
            using (var ms = new MemoryStream())
            {
                gp5.ExportScore(score, ms);
                Assert.True(ms.CanRead);
                Assert.True(ms.Length > 100);
            }
        }
    }
}
