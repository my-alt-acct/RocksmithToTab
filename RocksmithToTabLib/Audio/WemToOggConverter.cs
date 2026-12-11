// Pure-C# Wwise RIFF/RIFX Vorbis (.wem) to Ogg Vorbis (.ogg) converter with
// built-in Vorbis granule position recomputation (revorb).
// Ported from hcs64/ww2ogg (BSD-3-Clause: Copyright (c) 2002 Xiph.org Foundation,
// Copyright (c) 2009-2016 Adam Gashlin).

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;

namespace RocksmithToTabLib.Audio
{
    public static class WemToOggConverter
    {
        private static readonly uint[] OggCrcTable = BuildOggCrcTable();
        private static readonly Lazy<CodebookLibrary> AoTuV603Codebooks =
            new Lazy<CodebookLibrary>(() => LoadEmbeddedCodebooks("packed_codebooks_aoTuV_603.bin"));
        private static readonly Lazy<CodebookLibrary> StandardCodebooks =
            new Lazy<CodebookLibrary>(() => LoadEmbeddedCodebooks("packed_codebooks.bin"));

        /// <summary>
        /// Converts a Wwise RIFF/RIFX Vorbis (.wem) stream into a standard, seekable
        /// Ogg Vorbis (.ogg) byte array with accurate page granule positions.
        /// Tries aoTuV 6.03 codebooks first (standard for Rocksmith 2014 / Wwise 2013),
        /// falling back to standard Wwise 2010 codebooks if needed.
        /// </summary>
        public static byte[] Convert(byte[] wemBytes)
        {
            if (wemBytes == null || wemBytes.Length < 44)
                throw new InvalidDataException("WEM data is empty or truncated.");

            try
            {
                return ConvertWithCodebooks(wemBytes, AoTuV603Codebooks.Value, inlineCodebooks: false, fullSetup: false);
            }
            catch (Exception primaryEx)
            {
                try
                {
                    return ConvertWithCodebooks(wemBytes, StandardCodebooks.Value, inlineCodebooks: false, fullSetup: false);
                }
                catch
                {
                    try
                    {
                        return ConvertWithCodebooks(wemBytes, null, inlineCodebooks: true, fullSetup: true);
                    }
                    catch
                    {
                        throw new InvalidDataException($"Failed to convert WEM audio to OGG: {primaryEx.Message}", primaryEx);
                    }
                }
            }
        }

        public static byte[] Convert(Stream wemStream)
        {
            using (var ms = new MemoryStream())
            {
                wemStream.CopyTo(ms);
                return Convert(ms.ToArray());
            }
        }

        private static byte[] ConvertWithCodebooks(byte[] data, CodebookLibrary codebooks, bool inlineCodebooks, bool fullSetup)
        {
            var parser = new WwiseRiffVorbis(data, codebooks, inlineCodebooks, fullSetup);
            using (var output = new MemoryStream(data.Length + 8192))
            {
                parser.GenerateOgg(output);
                return output.ToArray();
            }
        }

        private static CodebookLibrary LoadEmbeddedCodebooks(string resourceSuffix)
        {
            var asm = Assembly.GetExecutingAssembly();
            string resName = null;
            foreach (var name in asm.GetManifestResourceNames())
            {
                if (name.EndsWith(resourceSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    resName = name;
                    break;
                }
            }
            if (resName == null)
                throw new InvalidOperationException($"Missing embedded codebook resource: {resourceSuffix}");

            using (var stream = asm.GetManifestResourceStream(resName))
            using (var ms = new MemoryStream())
            {
                stream.CopyTo(ms);
                return new CodebookLibrary(ms.ToArray());
            }
        }

        private static uint[] BuildOggCrcTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; ++i)
            {
                uint r = i << 24;
                for (int j = 0; j < 8; ++j)
                {
                    if ((r & 0x80000000u) != 0)
                        r = (r << 1) ^ 0x04c11db7u;
                    else
                        r <<= 1;
                }
                table[i] = r;
            }
            return table;
        }

        public static uint ComputeOggCrc(byte[] buffer, int offset, int length)
        {
            uint crc = 0;
            for (int i = 0; i < length; ++i)
            {
                crc = (crc << 8) ^ OggCrcTable[((crc >> 24) & 0xff) ^ buffer[offset + i]];
            }
            return crc;
        }

        private static int Ilog(uint v)
        {
            int ret = 0;
            while (v != 0)
            {
                ret++;
                v >>= 1;
            }
            return ret;
        }

        private static uint BookMapType1QuantVals(uint entries, uint dimensions)
        {
            int bits = Ilog(entries);
            int vals = (int)(entries >> ((bits - 1) * (int)(dimensions - 1) / (int)dimensions));
            if (vals < 1) vals = 1;

            while (true)
            {
                ulong acc = 1;
                ulong acc1 = 1;
                for (uint i = 0; i < dimensions; ++i)
                {
                    acc *= (ulong)vals;
                    acc1 *= (ulong)(vals + 1);
                }
                if (acc <= entries && acc1 > entries)
                    return (uint)vals;
                if (acc > entries)
                    vals--;
                else
                    vals++;
            }
        }

        private sealed class BitReader
        {
            private readonly byte[] _data;
            private int _pos;
            private readonly int _end;
            private byte _bitBuffer;
            private int _bitsLeft;

            public long TotalBitsRead { get; private set; }

            public BitReader(byte[] data, int offset, int length)
            {
                _data = data;
                _pos = offset;
                _end = offset + length;
            }

            public bool ReadBit()
            {
                if (_bitsLeft == 0)
                {
                    if (_pos >= _end)
                        throw new EndOfStreamException("Unexpected end of WEM bitstream.");
                    _bitBuffer = _data[_pos++];
                    _bitsLeft = 8;
                }
                TotalBitsRead++;
                _bitsLeft--;
                return (_bitBuffer & (0x80 >> _bitsLeft)) != 0;
            }

            public uint ReadBits(int count)
            {
                uint total = 0;
                for (int i = 0; i < count; ++i)
                {
                    if (ReadBit())
                        total |= (1u << i);
                }
                return total;
            }
        }

        private sealed class OggBitStream
        {
            private const int HeaderBytes = 27;
            private const int MaxSegments = 255;
            private const int SegmentSize = 255;
            private const int MaxPayload = MaxSegments * SegmentSize;

            private readonly Stream _os;
            private readonly byte[] _pageBuffer = new byte[HeaderBytes + MaxSegments + MaxPayload];
            private byte _bitBuffer;
            private int _bitsStored;
            private int _payloadBytes;
            private bool _first = true;
            private bool _continued;
            private ulong _granule;
            private uint _seqNo;

            public OggBitStream(Stream output)
            {
                _os = output;
            }

            public void SetGranule(ulong granule) => _granule = granule;

            public void PutBit(bool bit)
            {
                if (bit)
                    _bitBuffer |= (byte)(1 << _bitsStored);
                _bitsStored++;
                if (_bitsStored == 8)
                    FlushBits();
            }

            public void PutBits(uint value, int count)
            {
                for (int i = 0; i < count; ++i)
                    PutBit((value & (1u << i)) != 0);
            }

            public void PutByte(byte b) => PutBits(b, 8);

            public void PutAscii(string s)
            {
                foreach (char c in s)
                    PutByte((byte)c);
            }

            public void FlushBits()
            {
                if (_bitsStored == 0)
                    return;

                if (_payloadBytes == MaxPayload)
                    FlushPage(nextContinued: true, last: false);

                _pageBuffer[HeaderBytes + MaxSegments + _payloadBytes] = _bitBuffer;
                _payloadBytes++;
                _bitsStored = 0;
                _bitBuffer = 0;
            }

            public void FlushPage(bool nextContinued = false, bool last = false)
            {
                if (_payloadBytes != MaxPayload)
                    FlushBits();

                if (_payloadBytes == 0)
                    return;

                int segments = (_payloadBytes + SegmentSize) / SegmentSize;
                if (segments == MaxSegments + 1)
                    segments = MaxSegments;

                // Shift payload right behind the lacing table
                Buffer.BlockCopy(_pageBuffer, HeaderBytes + MaxSegments, _pageBuffer, HeaderBytes + segments, _payloadBytes);

                _pageBuffer[0] = (byte)'O';
                _pageBuffer[1] = (byte)'g';
                _pageBuffer[2] = (byte)'g';
                _pageBuffer[3] = (byte)'S';
                _pageBuffer[4] = 0;
                _pageBuffer[5] = (byte)((_continued ? 1 : 0) | (_first ? 2 : 0) | (last ? 4 : 0));

                WriteUInt64LE(_pageBuffer, 6, _granule);
                WriteUInt32LE(_pageBuffer, 14, 1); // serial number
                WriteUInt32LE(_pageBuffer, 18, _seqNo);
                WriteUInt32LE(_pageBuffer, 22, 0); // CRC placeholder
                _pageBuffer[26] = (byte)segments;

                int bytesLeft = _payloadBytes;
                for (int i = 0; i < segments; ++i)
                {
                    if (bytesLeft >= SegmentSize)
                    {
                        _pageBuffer[27 + i] = SegmentSize;
                        bytesLeft -= SegmentSize;
                    }
                    else
                    {
                        _pageBuffer[27 + i] = (byte)bytesLeft;
                        bytesLeft = 0;
                    }
                }

                int totalLen = HeaderBytes + segments + _payloadBytes;
                uint crc = ComputeOggCrc(_pageBuffer, 0, totalLen);
                WriteUInt32LE(_pageBuffer, 22, crc);

                _os.Write(_pageBuffer, 0, totalLen);

                _seqNo++;
                _first = false;
                _continued = nextContinued;
                _payloadBytes = 0;
            }

            private static void WriteUInt32LE(byte[] buf, int offset, uint val)
            {
                buf[offset] = (byte)(val & 0xff);
                buf[offset + 1] = (byte)((val >> 8) & 0xff);
                buf[offset + 2] = (byte)((val >> 16) & 0xff);
                buf[offset + 3] = (byte)((val >> 24) & 0xff);
            }

            private static void WriteUInt64LE(byte[] buf, int offset, ulong val)
            {
                for (int i = 0; i < 8; ++i)
                {
                    buf[offset + i] = (byte)(val & 0xff);
                    val >>= 8;
                }
            }
        }

        private sealed class CodebookLibrary
        {
            private readonly byte[] _data;
            private readonly int[] _offsets;
            private readonly int _count;

            public CodebookLibrary(byte[] raw)
            {
                int fileSize = raw.Length;
                int offsetOffset = (int)ReadUInt32LE(raw, fileSize - 4);
                _count = (fileSize - offsetOffset) / 4;
                _data = new byte[offsetOffset];
                Buffer.BlockCopy(raw, 0, _data, 0, offsetOffset);

                _offsets = new int[_count];
                for (int i = 0; i < _count; ++i)
                    _offsets[i] = (int)ReadUInt32LE(raw, offsetOffset + i * 4);
            }

            public void Rebuild(int id, OggBitStream os)
            {
                if (id < 0 || id >= _count - 1)
                    throw new InvalidDataException($"Invalid codebook id {id}");

                int offset = _offsets[id];
                int size = _offsets[id + 1] - offset;
                var reader = new BitReader(_data, offset, size);
                Rebuild(reader, size, os);
            }

            public static void Copy(BitReader bis, OggBitStream bos)
            {
                uint id = bis.ReadBits(24);
                uint dimensions = bis.ReadBits(16);
                uint entries = bis.ReadBits(24);
                if (id != 0x564342)
                    throw new InvalidDataException("Invalid Vorbis codebook identifier.");

                bos.PutBits(id, 24);
                bos.PutBits(dimensions, 16);
                bos.PutBits(entries, 24);

                uint ordered = bis.ReadBits(1);
                bos.PutBits(ordered, 1);
                if (ordered != 0)
                {
                    uint initialLen = bis.ReadBits(5);
                    bos.PutBits(initialLen, 5);

                    uint currentEntry = 0;
                    while (currentEntry < entries)
                    {
                        int nBits = Ilog(entries - currentEntry);
                        uint number = bis.ReadBits(nBits);
                        bos.PutBits(number, nBits);
                        currentEntry += number;
                    }
                    if (currentEntry > entries)
                        throw new InvalidDataException("Ordered codebook entry overflow.");
                }
                else
                {
                    uint sparse = bis.ReadBits(1);
                    bos.PutBits(sparse, 1);
                    for (uint i = 0; i < entries; ++i)
                    {
                        bool present = true;
                        if (sparse != 0)
                        {
                            uint p = bis.ReadBits(1);
                            bos.PutBits(p, 1);
                            present = p != 0;
                        }
                        if (present)
                        {
                            uint cwLen = bis.ReadBits(5);
                            bos.PutBits(cwLen, 5);
                        }
                    }
                }

                uint lookupType = bis.ReadBits(4);
                bos.PutBits(lookupType, 4);
                if (lookupType == 1)
                {
                    bos.PutBits(bis.ReadBits(32), 32);
                    bos.PutBits(bis.ReadBits(32), 32);
                    uint valueLength = bis.ReadBits(4);
                    uint sequenceFlag = bis.ReadBits(1);
                    bos.PutBits(valueLength, 4);
                    bos.PutBits(sequenceFlag, 1);

                    uint quantvals = BookMapType1QuantVals(entries, dimensions);
                    for (uint i = 0; i < quantvals; ++i)
                        bos.PutBits(bis.ReadBits((int)valueLength + 1), (int)valueLength + 1);
                }
                else if (lookupType != 0)
                {
                    throw new InvalidDataException($"Unsupported codebook lookup type {lookupType}");
                }
            }

            public static void Rebuild(BitReader bis, int cbSize, OggBitStream bos)
            {
                uint dimensions = bis.ReadBits(4);
                uint entries = bis.ReadBits(14);

                bos.PutBits(0x564342, 24);
                bos.PutBits(dimensions, 16);
                bos.PutBits(entries, 24);

                uint ordered = bis.ReadBits(1);
                bos.PutBits(ordered, 1);
                if (ordered != 0)
                {
                    uint initialLen = bis.ReadBits(5);
                    bos.PutBits(initialLen, 5);

                    uint currentEntry = 0;
                    while (currentEntry < entries)
                    {
                        int nBits = Ilog(entries - currentEntry);
                        uint number = bis.ReadBits(nBits);
                        bos.PutBits(number, nBits);
                        currentEntry += number;
                    }
                    if (currentEntry > entries)
                        throw new InvalidDataException("Ordered codebook entry overflow.");
                }
                else
                {
                    uint cwLenLen = bis.ReadBits(3);
                    uint sparse = bis.ReadBits(1);
                    if (cwLenLen == 0 || cwLenLen > 5)
                        throw new InvalidDataException("Invalid codeword length bit width.");
                    bos.PutBits(sparse, 1);

                    for (uint i = 0; i < entries; ++i)
                    {
                        bool present = true;
                        if (sparse != 0)
                        {
                            uint p = bis.ReadBits(1);
                            bos.PutBits(p, 1);
                            present = p != 0;
                        }
                        if (present)
                        {
                            uint cwLen = bis.ReadBits((int)cwLenLen);
                            bos.PutBits(cwLen, 5);
                        }
                    }
                }

                uint lookupType = bis.ReadBits(1);
                bos.PutBits(lookupType, 4);
                if (lookupType == 1)
                {
                    bos.PutBits(bis.ReadBits(32), 32);
                    bos.PutBits(bis.ReadBits(32), 32);
                    uint valueLength = bis.ReadBits(4);
                    uint sequenceFlag = bis.ReadBits(1);
                    bos.PutBits(valueLength, 4);
                    bos.PutBits(sequenceFlag, 1);

                    uint quantvals = BookMapType1QuantVals(entries, dimensions);
                    for (uint i = 0; i < quantvals; ++i)
                        bos.PutBits(bis.ReadBits((int)valueLength + 1), (int)valueLength + 1);
                }

                if (cbSize != 0 && (bis.TotalBitsRead / 8) + 1 != cbSize)
                    throw new InvalidDataException("Codebook rebuild size mismatch.");
            }
        }

        private sealed class WwiseRiffVorbis
        {
            private readonly byte[] _data;
            private readonly CodebookLibrary _codebooks;
            private readonly bool _inlineCodebooks;
            private readonly bool _fullSetup;
            private readonly bool _littleEndian;

            private readonly int _fmtOffset = -1, _fmtSize = -1;
            private readonly int _smplOffset = -1;
            private readonly int _vorbOffset = -1, _vorbSize = -1;
            private readonly int _dataOffset = -1, _dataSize = -1;

            private readonly ushort _channels;
            private readonly uint _sampleRate;
            private readonly uint _avgBytesPerSec;
            private readonly uint _loopCount, _loopStart, _loopEnd;
            private readonly uint _sampleCount;
            private readonly uint _setupPacketOffset;
            private readonly uint _firstAudioPacketOffset;
            private readonly byte _blocksize0Pow;
            private readonly byte _blocksize1Pow;
            private readonly bool _headerTriadPresent;
            private readonly bool _oldPacketHeaders;
            private readonly bool _noGranule;
            private readonly bool _modPackets;

            public WwiseRiffVorbis(byte[] data, CodebookLibrary codebooks, bool inlineCodebooks, bool fullSetup)
            {
                _data = data;
                _codebooks = codebooks;
                _inlineCodebooks = inlineCodebooks;
                _fullSetup = fullSetup;

                string magic = Encoding.ASCII.GetString(data, 0, 4);
                if (magic == "RIFF")
                    _littleEndian = true;
                else if (magic == "RIFX")
                    _littleEndian = false;
                else
                    throw new InvalidDataException("Missing RIFF/RIFX header.");

                int riffSize = (int)ReadU32(4) + 8;
                if (riffSize > data.Length)
                    throw new InvalidDataException("RIFF truncated.");

                if (Encoding.ASCII.GetString(data, 8, 4) != "WAVE")
                    throw new InvalidDataException("Missing WAVE header.");

                int chunkOffset = 12;
                while (chunkOffset < riffSize)
                {
                    if (chunkOffset + 8 > riffSize)
                        throw new InvalidDataException("Chunk header truncated.");

                    string chunkType = Encoding.ASCII.GetString(data, chunkOffset, 4);
                    int chunkSize = (int)ReadU32(chunkOffset + 4);

                    if (chunkType == "fmt ") { _fmtOffset = chunkOffset + 8; _fmtSize = chunkSize; }
                    else if (chunkType == "smpl") { _smplOffset = chunkOffset + 8; }
                    else if (chunkType == "vorb") { _vorbOffset = chunkOffset + 8; _vorbSize = chunkSize; }
                    else if (chunkType == "data") { _dataOffset = chunkOffset + 8; _dataSize = chunkSize; }

                    chunkOffset += 8 + chunkSize;
                }

                if (_fmtOffset == -1 || _dataOffset == -1)
                    throw new InvalidDataException("Missing fmt or data chunk.");

                if (_vorbOffset == -1)
                {
                    if (_fmtSize != 0x42)
                        throw new InvalidDataException("Expected 0x42 fmt chunk when vorb chunk is absent.");
                    _vorbOffset = _fmtOffset + 0x18;
                }
                else if (_fmtSize != 0x28 && _fmtSize != 0x18 && _fmtSize != 0x12)
                {
                    throw new InvalidDataException($"Unsupported fmt chunk size 0x{_fmtSize:X}.");
                }

                if (ReadU16(_fmtOffset) != 0xFFFF)
                    throw new InvalidDataException("WEM codec ID is not Wwise Vorbis (0xFFFF).");

                _channels = ReadU16(_fmtOffset + 2);
                _sampleRate = ReadU32(_fmtOffset + 4);
                _avgBytesPerSec = ReadU32(_fmtOffset + 8);
                if (ReadU16(_fmtOffset + 12) != 0 || ReadU16(_fmtOffset + 14) != 0)
                    throw new InvalidDataException("Unexpected WEM block align or bits-per-sample.");

                if (_smplOffset != -1 && _smplOffset + 0x34 <= data.Length)
                {
                    _loopCount = ReadU32(_smplOffset + 0x1C);
                    if (_loopCount == 1)
                    {
                        _loopStart = ReadU32(_smplOffset + 0x2C);
                        _loopEnd = ReadU32(_smplOffset + 0x30);
                    }
                }

                if (_vorbSize != -1 && _vorbSize != 0x28 && _vorbSize != 0x2A && _vorbSize != 0x2C && _vorbSize != 0x32 && _vorbSize != 0x34)
                    throw new InvalidDataException($"Unsupported vorb chunk size 0x{_vorbSize:X}.");

                _sampleCount = ReadU32(_vorbOffset);

                int setupOffsetFieldPos;
                if (_vorbSize == -1 || _vorbSize == 0x2A)
                {
                    _noGranule = true;
                    uint modSignal = ReadU32(_vorbOffset + 0x04);
                    if (modSignal != 0x4A && modSignal != 0x4B && modSignal != 0x69 && modSignal != 0x70)
                        _modPackets = true;
                    setupOffsetFieldPos = _vorbOffset + 0x10;
                }
                else
                {
                    setupOffsetFieldPos = _vorbOffset + 0x18;
                }

                _setupPacketOffset = ReadU32(setupOffsetFieldPos);
                _firstAudioPacketOffset = ReadU32(setupOffsetFieldPos + 4);

                if (_vorbSize == 0x28 || _vorbSize == 0x2C)
                {
                    _headerTriadPresent = true;
                    _oldPacketHeaders = true;
                }
                else
                {
                    int uidPos = (_vorbSize == -1 || _vorbSize == 0x2A) ? (_vorbOffset + 0x24) : (_vorbOffset + 0x2C);
                    _blocksize0Pow = data[uidPos + 4];
                    _blocksize1Pow = data[uidPos + 5];
                }

                if (_loopCount == 1)
                {
                    _loopEnd = _loopEnd == 0 ? _sampleCount : _loopEnd + 1;
                }
            }

            public void GenerateOgg(Stream output)
            {
                var os = new OggBitStream(output);
                bool[] modeBlockFlag = null;
                int modeBits = 0;

                if (_headerTriadPresent)
                    GenerateOggHeaderWithTriad(os);
                else
                    GenerateOggHeader(os, out modeBlockFlag, out modeBits);

                // Audio pages with built-in exact Vorbis granule calculation (revorb)
                int offset = _dataOffset + (int)_firstAudioPacketOffset;
                int dataEnd = _dataOffset + _dataSize;
                bool prevBlockFlag = false;

                int blockSize0 = _blocksize0Pow > 0 ? (1 << _blocksize0Pow) : 0;
                int blockSize1 = _blocksize1Pow > 0 ? (1 << _blocksize1Pow) : 0;
                ulong runningGranule = 0;
                int prevBlockSize = 0;
                bool hasAudioGranuleInfo = modeBlockFlag != null && blockSize0 > 0 && blockSize1 > 0;
                int packetIndex = 0;

                while (offset < dataEnd)
                {
                    ReadPacketHeader(offset, out int headerSize, out uint size, out uint rawGranule, out int payloadOffset, out int nextOffset);
                    if (offset + headerSize > dataEnd || payloadOffset + (int)size > dataEnd)
                        throw new InvalidDataException("Audio packet truncated.");

                    bool isLast = nextOffset >= dataEnd;
                    uint modeNum = 0;
                    bool curBlockFlag = false;

                    if (_modPackets)
                    {
                        if (modeBlockFlag == null)
                            throw new InvalidDataException("Missing Vorbis mode table for modified packets.");

                        var firstByteReader = new BitReader(_data, payloadOffset, 1);
                        modeNum = firstByteReader.ReadBits(modeBits);
                        uint remainder = firstByteReader.ReadBits(8 - modeBits);
                        curBlockFlag = modeBlockFlag[modeNum];

                        UpdateGranule(hasAudioGranuleInfo, curBlockFlag, blockSize0, blockSize1, isLast, rawGranule,
                            ref packetIndex, ref prevBlockSize, ref runningGranule, os);

                        os.PutBits(0, 1); // packet type 0 = audio
                        os.PutBits(modeNum, modeBits);

                        if (curBlockFlag)
                        {
                            bool nextBlockFlag = false;
                            if (nextOffset + headerSize <= dataEnd)
                            {
                                ReadPacketHeader(nextOffset, out _, out uint nextSize, out _, out int nextPayload, out _);
                                if (nextSize > 0 && nextPayload < dataEnd)
                                {
                                    var nextReader = new BitReader(_data, nextPayload, 1);
                                    uint nextMode = nextReader.ReadBits(modeBits);
                                    if (nextMode < modeBlockFlag.Length)
                                        nextBlockFlag = modeBlockFlag[nextMode];
                                }
                            }
                            os.PutBit(prevBlockFlag);
                            os.PutBit(nextBlockFlag);
                        }

                        prevBlockFlag = curBlockFlag;
                        os.PutBits(remainder, 8 - modeBits);
                    }
                    else
                    {
                        if (size == 0)
                            throw new InvalidDataException("Empty audio packet.");

                        if (hasAudioGranuleInfo)
                        {
                            var firstByteReader = new BitReader(_data, payloadOffset, 1);
                            uint pktType = firstByteReader.ReadBits(1);
                            if (pktType == 0)
                            {
                                modeNum = firstByteReader.ReadBits(modeBits);
                                if (modeNum < modeBlockFlag.Length)
                                    curBlockFlag = modeBlockFlag[modeNum];
                            }
                        }

                        UpdateGranule(hasAudioGranuleInfo, curBlockFlag, blockSize0, blockSize1, isLast, rawGranule,
                            ref packetIndex, ref prevBlockSize, ref runningGranule, os);

                        os.PutByte(_data[payloadOffset]);
                    }

                    for (int i = 1; i < size; ++i)
                        os.PutByte(_data[payloadOffset + i]);

                    offset = nextOffset;
                    os.FlushPage(nextContinued: false, last: isLast);
                }
            }

            private void UpdateGranule(
                bool hasAudioGranuleInfo,
                bool curBlockFlag,
                int blockSize0,
                int blockSize1,
                bool isLast,
                uint rawGranule,
                ref int packetIndex,
                ref int prevBlockSize,
                ref ulong runningGranule,
                OggBitStream os)
            {
                if (hasAudioGranuleInfo)
                {
                    int curBlockSize = curBlockFlag ? blockSize1 : blockSize0;
                    if (packetIndex > 0)
                    {
                        runningGranule += (ulong)((prevBlockSize + curBlockSize) / 4);
                    }
                    prevBlockSize = curBlockSize;
                    packetIndex++;

                    ulong pageGranule = runningGranule;
                    if (isLast && _sampleCount > 0 && (pageGranule == 0 || pageGranule > _sampleCount))
                        pageGranule = _sampleCount;
                    os.SetGranule(pageGranule);
                }
                else
                {
                    os.SetGranule(rawGranule == 0xFFFFFFFFu ? 1ul : rawGranule);
                }
            }

            private void GenerateOggHeader(OggBitStream os, out bool[] modeBlockFlag, out int modeBits)
            {
                modeBlockFlag = null;
                modeBits = 0;

                // 1. Identification packet
                os.SetGranule(0);
                os.PutByte(1);
                os.PutAscii("vorbis");
                os.PutBits(0, 32); // version
                os.PutBits(_channels, 8);
                os.PutBits(_sampleRate, 32);
                os.PutBits(0, 32); // bitrate_max
                os.PutBits(_avgBytesPerSec * 8, 32); // bitrate_nominal
                os.PutBits(0, 32); // bitrate_min
                os.PutBits(_blocksize0Pow, 4);
                os.PutBits(_blocksize1Pow, 4);
                os.PutBit(true); // framing
                os.FlushPage();

                // 2. Comment packet
                os.PutByte(3);
                os.PutAscii("vorbis");
                const string vendor = "RocksmithToTab WEM->OGG";
                os.PutBits((uint)vendor.Length, 32);
                os.PutAscii(vendor);
                if (_loopCount == 1)
                {
                    string s1 = $"LoopStart={_loopStart}";
                    string s2 = $"LoopEnd={_loopEnd}";
                    os.PutBits(2, 32);
                    os.PutBits((uint)s1.Length, 32);
                    os.PutAscii(s1);
                    os.PutBits((uint)s2.Length, 32);
                    os.PutAscii(s2);
                }
                else
                {
                    os.PutBits(0, 32);
                }
                os.PutBit(true);
                os.FlushPage();

                // 3. Setup packet
                os.PutByte(5);
                os.PutAscii("vorbis");

                int setupStart = _dataOffset + (int)_setupPacketOffset;
                ReadPacketHeader(setupStart, out _, out uint setupSize, out uint setupGranule, out int setupPayload, out int setupNext);
                if (setupGranule != 0)
                    throw new InvalidDataException("Setup packet granule != 0.");

                var ss = new BitReader(_data, setupPayload, (int)setupSize);

                uint codebookCountLess1 = ss.ReadBits(8);
                uint codebookCount = codebookCountLess1 + 1;
                os.PutBits(codebookCountLess1, 8);

                if (_inlineCodebooks)
                {
                    for (uint i = 0; i < codebookCount; ++i)
                    {
                        if (_fullSetup)
                            CodebookLibrary.Copy(ss, os);
                        else
                            CodebookLibrary.Rebuild(ss, 0, os);
                    }
                }
                else
                {
                    for (uint i = 0; i < codebookCount; ++i)
                    {
                        uint cbId = ss.ReadBits(10);
                        _codebooks.Rebuild((int)cbId, os);
                    }
                }

                // Time domain transforms (placeholder)
                os.PutBits(0, 6);
                os.PutBits(0, 16);

                if (_fullSetup)
                {
                    while (ss.TotalBitsRead < setupSize * 8L)
                        os.PutBit(ss.ReadBit());
                }
                else
                {
                    // Floors
                    uint floorCountLess1 = ss.ReadBits(6);
                    uint floorCount = floorCountLess1 + 1;
                    os.PutBits(floorCountLess1, 6);

                    for (uint i = 0; i < floorCount; ++i)
                    {
                        os.PutBits(1, 16); // floor type 1
                        uint partitions = ss.ReadBits(5);
                        os.PutBits(partitions, 5);

                        var partClasses = new uint[partitions];
                        uint maxClass = 0;
                        for (uint j = 0; j < partitions; ++j)
                        {
                            uint c = ss.ReadBits(4);
                            os.PutBits(c, 4);
                            partClasses[j] = c;
                            if (c > maxClass) maxClass = c;
                        }

                        var classDims = new uint[maxClass + 1];
                        for (uint j = 0; j <= maxClass; ++j)
                        {
                            uint dimLess1 = ss.ReadBits(3);
                            os.PutBits(dimLess1, 3);
                            classDims[j] = dimLess1 + 1;

                            uint subclasses = ss.ReadBits(2);
                            os.PutBits(subclasses, 2);
                            if (subclasses != 0)
                            {
                                uint masterbook = ss.ReadBits(8);
                                os.PutBits(masterbook, 8);
                                if (masterbook >= codebookCount)
                                    throw new InvalidDataException("Invalid floor1 masterbook.");
                            }

                            for (uint k = 0; k < (1u << (int)subclasses); ++k)
                            {
                                uint subBookPlus1 = ss.ReadBits(8);
                                os.PutBits(subBookPlus1, 8);
                                int subBook = (int)subBookPlus1 - 1;
                                if (subBook >= 0 && subBook >= codebookCount)
                                    throw new InvalidDataException("Invalid floor1 subclass book.");
                            }
                        }

                        os.PutBits(ss.ReadBits(2), 2); // multiplier
                        uint rangebits = ss.ReadBits(4);
                        os.PutBits(rangebits, 4);

                        for (uint j = 0; j < partitions; ++j)
                        {
                            uint cls = partClasses[j];
                            for (uint k = 0; k < classDims[cls]; ++k)
                                os.PutBits(ss.ReadBits((int)rangebits), (int)rangebits);
                        }
                    }

                    // Residues
                    uint residueCountLess1 = ss.ReadBits(6);
                    uint residueCount = residueCountLess1 + 1;
                    os.PutBits(residueCountLess1, 6);

                    for (uint i = 0; i < residueCount; ++i)
                    {
                        uint resType = ss.ReadBits(2);
                        os.PutBits(resType, 16);
                        if (resType > 2)
                            throw new InvalidDataException("Invalid residue type.");

                        os.PutBits(ss.ReadBits(24), 24);
                        os.PutBits(ss.ReadBits(24), 24);
                        os.PutBits(ss.ReadBits(24), 24);
                        uint classifLess1 = ss.ReadBits(6);
                        uint classif = classifLess1 + 1;
                        os.PutBits(classifLess1, 6);
                        uint classbook = ss.ReadBits(8);
                        os.PutBits(classbook, 8);
                        if (classbook >= codebookCount)
                            throw new InvalidDataException("Invalid residue classbook.");

                        var cascade = new uint[classif];
                        for (uint j = 0; j < classif; ++j)
                        {
                            uint lowBits = ss.ReadBits(3);
                            os.PutBits(lowBits, 3);
                            uint bitflag = ss.ReadBits(1);
                            os.PutBits(bitflag, 1);
                            uint highBits = 0;
                            if (bitflag != 0)
                            {
                                highBits = ss.ReadBits(5);
                                os.PutBits(highBits, 5);
                            }
                            cascade[j] = highBits * 8 + lowBits;
                        }

                        for (uint j = 0; j < classif; ++j)
                        {
                            for (int k = 0; k < 8; ++k)
                            {
                                if ((cascade[j] & (1u << k)) != 0)
                                {
                                    uint book = ss.ReadBits(8);
                                    os.PutBits(book, 8);
                                    if (book >= codebookCount)
                                        throw new InvalidDataException("Invalid residue book.");
                                }
                            }
                        }
                    }

                    // Mappings
                    uint mappingCountLess1 = ss.ReadBits(6);
                    uint mappingCount = mappingCountLess1 + 1;
                    os.PutBits(mappingCountLess1, 6);

                    for (uint i = 0; i < mappingCount; ++i)
                    {
                        os.PutBits(0, 16); // mapping type 0
                        uint submapsFlag = ss.ReadBits(1);
                        os.PutBits(submapsFlag, 1);
                        uint submaps = 1;
                        if (submapsFlag != 0)
                        {
                            uint smLess1 = ss.ReadBits(4);
                            submaps = smLess1 + 1;
                            os.PutBits(smLess1, 4);
                        }

                        uint polarFlag = ss.ReadBits(1);
                        os.PutBits(polarFlag, 1);
                        if (polarFlag != 0)
                        {
                            uint stepsLess1 = ss.ReadBits(8);
                            uint steps = stepsLess1 + 1;
                            os.PutBits(stepsLess1, 8);
                            int chBits = Ilog((uint)(_channels - 1));
                            for (uint j = 0; j < steps; ++j)
                            {
                                uint mag = ss.ReadBits(chBits);
                                uint ang = ss.ReadBits(chBits);
                                os.PutBits(mag, chBits);
                                os.PutBits(ang, chBits);
                                if (ang == mag || mag >= _channels || ang >= _channels)
                                    throw new InvalidDataException("Invalid Vorbis channel coupling.");
                            }
                        }

                        uint reserved = ss.ReadBits(2);
                        os.PutBits(reserved, 2);
                        if (reserved != 0)
                            throw new InvalidDataException("Non-zero mapping reserved field.");

                        if (submaps > 1)
                        {
                            for (uint j = 0; j < _channels; ++j)
                            {
                                uint mux = ss.ReadBits(4);
                                os.PutBits(mux, 4);
                                if (mux >= submaps)
                                    throw new InvalidDataException("mapping_mux >= submaps.");
                            }
                        }

                        for (uint j = 0; j < submaps; ++j)
                        {
                            os.PutBits(ss.ReadBits(8), 8); // time config
                            uint floorNum = ss.ReadBits(8);
                            os.PutBits(floorNum, 8);
                            if (floorNum >= floorCount)
                                throw new InvalidDataException("Invalid floor mapping.");
                            uint resNum = ss.ReadBits(8);
                            os.PutBits(resNum, 8);
                            if (resNum >= residueCount)
                                throw new InvalidDataException("Invalid residue mapping.");
                        }
                    }

                    // Modes
                    uint modeCountLess1 = ss.ReadBits(6);
                    uint modeCount = modeCountLess1 + 1;
                    os.PutBits(modeCountLess1, 6);

                    modeBlockFlag = new bool[modeCount];
                    modeBits = Ilog(modeCount - 1);

                    for (uint i = 0; i < modeCount; ++i)
                    {
                        uint blockFlag = ss.ReadBits(1);
                        os.PutBits(blockFlag, 1);
                        modeBlockFlag[i] = blockFlag != 0;

                        os.PutBits(0, 16); // window type
                        os.PutBits(0, 16); // transform type

                        uint mapping = ss.ReadBits(8);
                        os.PutBits(mapping, 8);
                        if (mapping >= mappingCount)
                            throw new InvalidDataException("Invalid mode mapping.");
                    }

                    os.PutBit(true); // framing
                }

                os.FlushPage();

                if ((ss.TotalBitsRead + 7) / 8 != setupSize)
                    throw new InvalidDataException("Setup packet bit length mismatch.");
                if (setupNext != _dataOffset + (int)_firstAudioPacketOffset)
                    throw new InvalidDataException("First audio packet does not immediately follow setup packet.");
            }

            private void GenerateOggHeaderWithTriad(OggBitStream os)
            {
                int offset = _dataOffset + (int)_setupPacketOffset;

                // Identification packet
                ReadPacketHeader(offset, out _, out uint idSize, out uint idGranule, out int idPayload, out int nextOff);
                if (idGranule != 0 || _data[idPayload] != 1)
                    throw new InvalidDataException("Invalid triad identification packet.");
                for (int i = 0; i < idSize; ++i) os.PutByte(_data[idPayload + i]);
                os.FlushPage();
                offset = nextOff;

                // Comment packet
                ReadPacketHeader(offset, out _, out uint cmtSize, out uint cmtGranule, out int cmtPayload, out nextOff);
                if (cmtGranule != 0 || _data[cmtPayload] != 3)
                    throw new InvalidDataException("Invalid triad comment packet.");
                for (int i = 0; i < cmtSize; ++i) os.PutByte(_data[cmtPayload + i]);
                os.FlushPage();
                offset = nextOff;

                // Setup packet
                ReadPacketHeader(offset, out _, out uint setupSize, out uint setupGranule, out int setupPayload, out nextOff);
                if (setupGranule != 0)
                    throw new InvalidDataException("Invalid triad setup packet granule.");

                var ss = new BitReader(_data, setupPayload, (int)setupSize);
                uint type = ss.ReadBits(8);
                if (type != 5) throw new InvalidDataException("Wrong type for setup packet.");
                os.PutBits(type, 8);
                for (int i = 0; i < 6; ++i) os.PutBits(ss.ReadBits(8), 8);
                uint cbCountLess1 = ss.ReadBits(8);
                os.PutBits(cbCountLess1, 8);
                for (uint i = 0; i <= cbCountLess1; ++i) CodebookLibrary.Copy(ss, os);
                while (ss.TotalBitsRead < setupSize * 8L) os.PutBit(ss.ReadBit());
                os.FlushPage();
            }

            private void ReadPacketHeader(int offset, out int headerSize, out uint size, out uint granule, out int payloadOffset, out int nextOffset)
            {
                if (_oldPacketHeaders)
                {
                    headerSize = 8;
                    size = ReadU32(offset);
                    granule = ReadU32(offset + 4);
                }
                else
                {
                    headerSize = _noGranule ? 2 : 6;
                    size = ReadU16(offset);
                    granule = _noGranule ? 0u : ReadU32(offset + 2);
                }
                payloadOffset = offset + headerSize;
                nextOffset = payloadOffset + (int)size;
            }

            private ushort ReadU16(int offset)
            {
                return _littleEndian
                    ? (ushort)(_data[offset] | (_data[offset + 1] << 8))
                    : (ushort)((_data[offset] << 8) | _data[offset + 1]);
            }

            private uint ReadU32(int offset)
            {
                return _littleEndian ? ReadUInt32LE(_data, offset) : ReadUInt32BE(_data, offset);
            }
        }

        private static uint ReadUInt32LE(byte[] data, int offset)
        {
            return (uint)(data[offset]
                | (data[offset + 1] << 8)
                | (data[offset + 2] << 16)
                | (data[offset + 3] << 24));
        }

        private static uint ReadUInt32BE(byte[] data, int offset)
        {
            return (uint)((data[offset] << 24)
                | (data[offset + 1] << 16)
                | (data[offset + 2] << 8)
                | data[offset + 3]);
        }
    }
}
