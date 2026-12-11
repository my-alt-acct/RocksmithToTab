using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using RocksmithToTabLib.Audio;
using Xunit;

namespace RocksmithToTabLib.Tests
{
    public class AudioExtractionTests
    {
        [Fact]
        public void ExtractWemFileIdFromBnk_ParsesLittleEndianDidxChunk()
        {
            uint expectedId = 987654321u;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.ASCII))
            {
                // BKHD chunk (size 8)
                bw.Write(Encoding.ASCII.GetBytes("BKHD"));
                bw.Write(8u);
                bw.Write(88u); // Wwise version
                bw.Write(12345u); // bankId

                // DIDX chunk (size 12: fileId, offset, length)
                bw.Write(Encoding.ASCII.GetBytes("DIDX"));
                bw.Write(12u);
                bw.Write(expectedId);
                bw.Write(0u);
                bw.Write(51200u);

                var parsed = PsarcAudioExtractor.ExtractWemFileIdFromBnk(ms.ToArray());
                Assert.Equal(expectedId, parsed);
            }
        }

        [Fact]
        public void ExtractWemFileIdFromBnk_FallsBackToHircSoundSfxObject()
        {
            uint expectedId = 44556677u;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.ASCII))
            {
                // BKHD
                bw.Write(Encoding.ASCII.GetBytes("BKHD"));
                bw.Write(8u);
                bw.Write(88u);
                bw.Write(1u);

                // HIRC with 1 Sound SFX object (type=2, len=16)
                bw.Write(Encoding.ASCII.GetBytes("HIRC"));
                bw.Write(4u + 1u + 4u + 16u);
                bw.Write(1u); // object count
                bw.Write((byte)2); // Sound SFX
                bw.Write(16u); // obj len
                bw.Write(100u); // soundId
                bw.Write(0u);   // pluginId
                bw.Write(1u);   // streamType
                bw.Write(expectedId); // sourceId / fileId

                var parsed = PsarcAudioExtractor.ExtractWemFileIdFromBnk(ms.ToArray());
                Assert.Equal(expectedId, parsed);
            }
        }

        [Fact]
        public void WemToOggConverter_ConvertsValidWwiseVorbisToRevorbedOggPages()
        {
            // Build a minimal, structurally valid Wwise 2013 RIFF Vorbis WEM file:
            // - 0x42 fmt chunk (embedded vorb header with _no_granule=true, _mod_packets=true)
            // - stripped setup packet referencing codebook 0 from embedded aoTuV 6.03 codebooks,
            //   1 floor, 1 residue, 1 mapping, 2 modes (mode 0 = short 256, mode 1 = long 2048)
            // - 3 modified Vorbis audio packets (short, long, short)
            byte[] setupPayload = BuildMinimalStrippedSetupPacket();

            // 3 tiny audio packets (2-byte headers because _no_granule=true)
            // mode_bits = ilog(2 - 1) = 1 bit (LSB of first byte selects mode 0=short or 1=long)
            byte[] pkt0 = new byte[] { 0x00, 0xAA }; // mode 0 (short: 256)
            byte[] pkt1 = new byte[] { 0x01, 0xBB }; // mode 1 (long: 2048)
            byte[] pkt2 = new byte[] { 0x00, 0xCC }; // mode 0 (short: 256)

            byte[] dataChunk;
            uint firstAudioOffset;
            using (var ds = new MemoryStream())
            using (var dw = new BinaryWriter(ds))
            {
                dw.Write((ushort)setupPayload.Length);
                dw.Write(setupPayload);
                firstAudioOffset = (uint)ds.Position;

                dw.Write((ushort)pkt0.Length); dw.Write(pkt0);
                dw.Write((ushort)pkt1.Length); dw.Write(pkt1);
                dw.Write((ushort)pkt2.Length); dw.Write(pkt2);
                dataChunk = ds.ToArray();
            }

            byte[] wem;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                // Placeholder RIFF header
                bw.Write(Encoding.ASCII.GetBytes("RIFF"));
                bw.Write(0u);
                bw.Write(Encoding.ASCII.GetBytes("WAVE"));

                // fmt chunk (0x42 bytes = 0x18 standard + 0x2A inline vorb)
                bw.Write(Encoding.ASCII.GetBytes("fmt "));
                bw.Write(0x42u);
                bw.Write((ushort)0xFFFF); // codec id
                bw.Write((ushort)2);      // channels
                bw.Write(44100u);         // sample rate
                bw.Write(16000u);         // avg bytes/sec
                bw.Write((ushort)0);      // block align
                bw.Write((ushort)0);      // bps
                bw.Write((ushort)(0x42 - 0x12)); // extra fmt len
                bw.Write((ushort)0);      // ext_unk
                bw.Write(3u);             // subtype (stereo)

                // Inline vorb (0x2A bytes at fmt + 0x18)
                bw.Write(2000u);          // +0x00: sample_count
                bw.Write(0xD9u);          // +0x04: mod_signal (triggers _mod_packets = true)
                bw.Write(0u);             // +0x08
                bw.Write(0u);             // +0x0C
                bw.Write(0u);             // +0x10: setup_packet_offset
                bw.Write(firstAudioOffset); // +0x14: first_audio_packet_offset
                bw.Write(0u);             // +0x18
                bw.Write(0u);             // +0x1C
                bw.Write(0u);             // +0x20
                bw.Write(0u);             // +0x24: uid
                bw.Write((byte)8);        // +0x28: blocksize_0_pow (256)
                bw.Write((byte)11);       // +0x29: blocksize_1_pow (2048)

                // data chunk
                bw.Write(Encoding.ASCII.GetBytes("data"));
                bw.Write((uint)dataChunk.Length);
                bw.Write(dataChunk);

                wem = ms.ToArray();
                uint riffPayloadLen = (uint)(wem.Length - 8);
                BitConverter.GetBytes(riffPayloadLen).CopyTo(wem, 4);
            }

            byte[] ogg = WemToOggConverter.Convert(wem);

            // Parse every Ogg page and verify magic, CRC32, Vorbis headers, revorbed granule positions, and EOS
            var pages = ParseOggPages(ogg);
            Assert.Equal(6, pages.Count); // 3 header pages + 3 audio pages

            // Verify header packet signatures
            Assert.Equal("\x01vorbis", Encoding.ASCII.GetString(pages[0].Payload, 0, 7));
            Assert.Equal("\x03vorbis", Encoding.ASCII.GetString(pages[1].Payload, 0, 7));
            Assert.Equal("\x05vorbis", Encoding.ASCII.GetString(pages[2].Payload, 0, 7));

            // Verify revorbed granule progression:
            // pkt0 (short 256): granule = 0
            // pkt1 (long 2048): granule = (256 + 2048) / 4 = 576
            // pkt2 (short 256): granule = 576 + (2048 + 256) / 4 = 1152
            Assert.Equal(0ul, pages[3].Granule);
            Assert.Equal(576ul, pages[4].Granule);
            Assert.Equal(1152ul, pages[5].Granule);
            Assert.True((pages[0].Flags & 0x02) != 0, "First page must have BOS flag.");
            Assert.True((pages[5].Flags & 0x04) != 0, "Last page must have EOS flag.");
        }

        private static byte[] BuildMinimalStrippedSetupPacket()
        {
            var bits = new List<bool>();
            void WriteBits(uint val, int count)
            {
                for (int i = 0; i < count; ++i)
                    bits.Add(((val >> i) & 1u) != 0);
            }

            WriteBits(0, 8);  // codebook_count_less1 = 0 => 1 codebook
            WriteBits(0, 10); // codebook_id[0] = 0 (exists in aoTuV 603)

            // 1 floor
            WriteBits(0, 6);  // floor_count_less1 = 0
            WriteBits(1, 5);  // partitions = 1
            WriteBits(0, 4);  // partition_class[0] = 0
            WriteBits(0, 3);  // class_dimensions_less1 = 0 => dim=1
            WriteBits(0, 2);  // class_subclasses = 0
            WriteBits(0, 8);  // subclass_book_plus1 = 0 => -1 (unused)
            WriteBits(0, 2);  // multiplier_less1 = 0
            WriteBits(1, 4);  // rangebits = 1
            WriteBits(0, 1);  // X value

            // 1 residue
            WriteBits(0, 6);  // residue_count_less1 = 0
            WriteBits(0, 2);  // residue_type = 0
            WriteBits(0, 24); // begin
            WriteBits(64, 24);// end
            WriteBits(15, 24);// partition_size_less1
            WriteBits(0, 6);  // classifications_less1 = 0
            WriteBits(0, 8);  // classbook = 0
            WriteBits(0, 3);  // cascade low_bits = 0
            WriteBits(0, 1);  // cascade high_flag = 0

            // 1 mapping
            WriteBits(0, 6);  // mapping_count_less1 = 0
            WriteBits(0, 1);  // submaps_flag = 0 (1 submap)
            WriteBits(0, 1);  // square_polar_flag = 0
            WriteBits(0, 2);  // reserved = 0
            WriteBits(0, 8);  // time_config
            WriteBits(0, 8);  // floor_number = 0
            WriteBits(0, 8);  // residue_number = 0

            // 2 modes: mode 0 (short), mode 1 (long)
            WriteBits(1, 6);  // mode_count_less1 = 1 => 2 modes
            WriteBits(0, 1);  // mode 0 block_flag = 0
            WriteBits(0, 8);  // mode 0 mapping = 0
            WriteBits(1, 1);  // mode 1 block_flag = 1
            WriteBits(0, 8);  // mode 1 mapping = 0

            int byteCount = (bits.Count + 7) / 8;
            var bytes = new byte[byteCount];
            for (int i = 0; i < bits.Count; ++i)
            {
                if (bits[i])
                    bytes[i / 8] |= (byte)(1 << (i % 8));
            }
            return bytes;
        }

        private sealed class OggPageInfo
        {
            public byte Flags;
            public ulong Granule;
            public byte[] Payload;
        }

        private static List<OggPageInfo> ParseOggPages(byte[] ogg)
        {
            var result = new List<OggPageInfo>();
            int pos = 0;
            while (pos < ogg.Length)
            {
                Assert.Equal("OggS", Encoding.ASCII.GetString(ogg, pos, 4));
                byte flags = ogg[pos + 5];
                ulong granule = BitConverter.ToUInt64(ogg, pos + 6);
                uint storedCrc = BitConverter.ToUInt32(ogg, pos + 22);
                int segCount = ogg[pos + 26];

                int payloadLen = 0;
                for (int i = 0; i < segCount; ++i)
                    payloadLen += ogg[pos + 27 + i];

                int pageLen = 27 + segCount + payloadLen;

                // Verify Ogg page CRC32
                var pageCopy = new byte[pageLen];
                Buffer.BlockCopy(ogg, pos, pageCopy, 0, pageLen);
                pageCopy[22] = pageCopy[23] = pageCopy[24] = pageCopy[25] = 0;
                uint computedCrc = WemToOggConverter.ComputeOggCrc(pageCopy, 0, pageLen);
                Assert.Equal(storedCrc, computedCrc);

                var payload = new byte[payloadLen];
                Buffer.BlockCopy(ogg, pos + 27 + segCount, payload, 0, payloadLen);
                result.Add(new OggPageInfo { Flags = flags, Granule = granule, Payload = payload });

                pos += pageLen;
            }
            return result;
        }
    }
}
