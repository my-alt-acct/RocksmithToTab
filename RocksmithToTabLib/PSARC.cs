/// Taken from the RocksmithToolkitLib
/// At the moment, I need my own version of this class, because the original
/// decompresses the whole psarc and opens a file handle for each and every
/// file inside the psarc. For larger archives (e.g. songs.psarc), this exceeds
/// the file handle limit on Mac. This modified class only decompresses individual
/// files on demand and thus circumvents the problem, but it only has read support
/// since I couldn't figure out a sensible way to do both without severely breaking
/// the interface.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using RocksmithToolkitLib.PSARC;
using RocksmithToolkitLib.Extensions;

namespace RocksmithToTabLib
{
	public class PSARC : IDisposable
	{
		private Stream _ownedStream;
		private class Header
		{
			public uint MagicNumber;
			public uint VersionNumber;
			public uint CompressionMethod;
			public uint TotalTOCSize;
			public uint TOCEntrySize;
			public uint numFiles;
			public uint blockSize;
			public uint archiveFlags;
			public Header()
			{
				this.MagicNumber = 1347633490;
				this.VersionNumber = 65540;
				this.CompressionMethod = 2053925218;
				this.TOCEntrySize = 30;
				this.numFiles = 0;
				this.blockSize = 65536;
				this.archiveFlags = 0;
			}
		}

		private PSARC.Header header = new PSARC.Header();
		public List<Entry> Entries
		{
			get;
			private set;
		}

		public PSARC()
		{
			this.Entries = new List<Entry>();
			this.Entries.Add(new Entry
			{
				id = 0
			});
		}

		public void ReadNames()
		{
			this.Entries[0].Name = "NamesBlock.bin";
			Stream data = this.Entries[0].Data.OpenStream();
			BinaryReader binaryReader = new BinaryReader(data);
			StringBuilder stringBuilder = new StringBuilder(100);
			int index = 1;
			while (data.Position < data.Length)
			{
				char c = binaryReader.ReadChar();
				if (c == '\n')
				{
					this.Entries[index++].Name = stringBuilder.ToString();
					stringBuilder = new StringBuilder();
				}
				else
				{
					stringBuilder.Append(c);
				}
			}
			this.Entries[index].Name = stringBuilder.ToString();
			data.Seek(0, SeekOrigin.Begin);
            this.Entries.Remove(this.Entries[0]);
		}

        private void inflateEntries(BigEndianBinaryReader reader, uint[] zLengths, uint blockSize)
        {
            foreach (Entry current in this.Entries)
            {
                current.Data = new Entry.DataPointer(current, reader, zLengths, blockSize);
            }
        }

		public void Read(Stream str)
		{
			this.Entries.Clear();
			BigEndianBinaryReader bigEndianBinaryReader = new BigEndianBinaryReader(str);
			this.header.MagicNumber = bigEndianBinaryReader.ReadUInt32();
			this.header.VersionNumber = bigEndianBinaryReader.ReadUInt32();
			this.header.CompressionMethod = bigEndianBinaryReader.ReadUInt32();
			this.header.TotalTOCSize = bigEndianBinaryReader.ReadUInt32();
			this.header.TOCEntrySize = bigEndianBinaryReader.ReadUInt32();
			this.header.numFiles = bigEndianBinaryReader.ReadUInt32();
			this.header.blockSize = bigEndianBinaryReader.ReadUInt32();
			this.header.archiveFlags = bigEndianBinaryReader.ReadUInt32();

            var tocStream = str;
            BigEndianBinaryReader bigEndianBinaryReaderTOC = bigEndianBinaryReader;
            if (this.header.archiveFlags == 4)
            {
                var decStream = new MemoryStream();
                using (var outputStream = new MemoryStream())
                {
                    PsarcDecryptor.DecryptTOC(str, outputStream, this.header.TotalTOCSize);

                    int bytesRead;
                    byte[] buffer = new byte[30000];

                    int decMax = (int)this.header.TotalTOCSize - 32;
                    int decSize = 0;
                    outputStream.Seek(0, SeekOrigin.Begin);
                    while ((bytesRead = outputStream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        decSize += bytesRead;
                        if (decSize > decMax) bytesRead = decMax - (decSize - bytesRead);
                        decStream.Write(buffer, 0, bytesRead);
                    }
                }

                decStream.Seek(0, SeekOrigin.Begin);
                str.Seek(this.header.TotalTOCSize, SeekOrigin.Begin);
                tocStream = decStream;
                bigEndianBinaryReaderTOC = new BigEndianBinaryReader(tocStream);
            }

			if (this.header.MagicNumber == 1347633490)
			{
				if (this.header.CompressionMethod == 2053925218)
				{
					byte b = 1;
					uint num = 256;
					do
					{
						num *= 256;
						b += 1;
					}
					while (num < this.header.blockSize);
					int num2 = 0;
					while (num2 < this.header.numFiles)
					{
						this.Entries.Add(new Entry
						{
							id = num2,
                            MD5 = bigEndianBinaryReaderTOC.ReadBytes(16),
                            zIndex = bigEndianBinaryReaderTOC.ReadUInt32(),
                            Length = bigEndianBinaryReaderTOC.ReadUInt40(),
                            Offset = bigEndianBinaryReaderTOC.ReadUInt40()
						});
						num2++;
					}

                    long decMax = (this.header.archiveFlags == 4) ? 32 : 0;
                    uint num3 = (this.header.TotalTOCSize - (uint)(tocStream.Position + decMax)) / (uint)b;
					uint[] array = new uint[num3];
					num2 = 0;
					while (num2 < num3)
					{
						switch (b)
						{
						case 2:
                            array[num2] = (uint)bigEndianBinaryReaderTOC.ReadUInt16();
							break;
						case 3:
                            array[num2] = bigEndianBinaryReaderTOC.ReadUInt24();
							break;
						case 4:
                            array[num2] = bigEndianBinaryReaderTOC.ReadUInt32();
							break;
						}
						num2++;
					}
					this.inflateEntries(bigEndianBinaryReader, array.ToArray<uint>(), this.header.blockSize);
					this.ReadNames();
				}
			}
            if (tocStream != str)
            {
                tocStream.Dispose();
            }
		}

        public void Dispose()
        {
            _ownedStream?.Dispose();
            _ownedStream = null;
        }

	}

    internal static class PsarcDecryptor
    {
        private static readonly byte[] PsarcKey = new byte[32]
        {
            0xC5, 0x3D, 0xB2, 0x38, 0x70, 0xA1, 0xA2, 0xF7,
            0x1C, 0xAE, 0x64, 0x06, 0x1F, 0xDD, 0x0E, 0x11,
            0x57, 0x30, 0x9D, 0xC8, 0x52, 0x04, 0xD4, 0xC5,
            0xBF, 0xDF, 0x25, 0x09, 0x0D, 0xF2, 0x57, 0x2C
        };

        public static void DecryptTOC(Stream input, Stream output, long len)
        {
            using (var aes = Aes.Create())
            {
                aes.Padding = PaddingMode.None;
                aes.Mode = CipherMode.CFB;
                aes.BlockSize = 128;
                aes.FeedbackSize = 128;
                aes.IV = new byte[16];
                aes.Key = PsarcKey;

                Crypto(input, output, aes.CreateDecryptor(), len);
            }
        }

        private static void Crypto(Stream input, Stream output, ICryptoTransform transform, long len)
        {
            var buffer = new byte[512];
            int pad = buffer.Length - (int)(len % buffer.Length);
            using (var coder = new CryptoStream(output, transform, CryptoStreamMode.Write, true))
            {
                while (input.Position < len)
                {
                    int size = (int)Math.Min(len - input.Position, buffer.Length);
                    int bytesRead = input.Read(buffer, 0, size);
                    if (bytesRead <= 0)
                        break;
                    coder.Write(buffer, 0, bytesRead);
                }

                if (pad > 0)
                    coder.Write(new byte[pad], 0, pad);

                coder.Flush();
            }

            output.Seek(0, SeekOrigin.Begin);
            output.Flush();
        }
    }


    public class Entry
    {
        private string _name;
        public int id
        {
            get;
            set;
        }
        public ulong Length
        {
            get;
            set;
        }
        public byte[] MD5
        {
            get;
            set;
        }
        public string Name
        {
            get
            {
                return this._name;
            }
            set
            {
                this._name = value;
                this.UpdateNameMD5();
            }
        }
        public uint zIndex
        {
            get;
            set;
        }
        public ulong Offset
        {
            get;
            set;
        }
        public DataPointer Data
        {
            get;
            set;
        }
        public Entry()
        {
            this.Name = string.Empty;
        }
        public override string ToString()
        {
            return this.Name;
        }
        public void UpdateNameMD5()
        {
            using (var md5 = System.Security.Cryptography.MD5.Create())
            {
                this.MD5 = md5.ComputeHash(Encoding.ASCII.GetBytes(this.Name));
            }
        }


        public class DataPointer
        {
            private Entry entry;
            private BigEndianBinaryReader reader;
            private uint[] zLengths;
            private uint blockSize;

            public DataPointer(Entry entry, BigEndianBinaryReader reader, uint[] zLengths, uint blockSize)
            {
                this.entry = entry;
                this.reader = reader;
                this.zLengths = zLengths;
                this.blockSize = blockSize;
            }


            public Stream OpenStream()
            {
                var output = new MemoryStream();
                if (entry.Length != 0)
                {
                    reader.BaseStream.Position = (long)entry.Offset;
                    uint num = entry.zIndex;
                    uint expectedBlocks = (uint)((entry.Length + blockSize - 1) / blockSize);
                    for (uint blockIdx = 0; blockIdx < expectedBlocks; blockIdx++, num++)
                    {
                        long remaining = (long)entry.Length - output.Length;
                        int expectedBlockOut = (int)Math.Min((long)blockSize, remaining);
                        uint zLen = zLengths[num];
                        if (zLen == 0)
                        {
                            byte[] array = reader.ReadBytes((int)blockSize);
                            output.Write(array, 0, Math.Min(expectedBlockOut, array.Length));
                        }
                        else if (zLen == (uint)expectedBlockOut)
                        {
                            // Usually an uncompressed final block, though in rare archives a
                            // zlib-compressed block happens to have compressedSize == uncompressedSize.
                            // Only accept inflation if it passes full deflate + Adler-32 AND matches
                            // expectedBlockOut exactly; otherwise keep the raw uncompressed bytes.
                            byte[] array = reader.ReadBytes((int)zLen);
                            if (IsZlibHeader(array) && TryInflateZlib(array, out byte[] inflated) && inflated.Length == expectedBlockOut)
                            {
                                output.Write(inflated, 0, inflated.Length);
                            }
                            else
                            {
                                output.Write(array, 0, array.Length);
                            }
                        }
                        else
                        {
                            byte[] array = reader.ReadBytes((int)zLen);
                            if (IsZlibHeader(array) && TryInflateZlib(array, out byte[] inflated) && inflated.Length == expectedBlockOut)
                            {
                                output.Write(inflated, 0, inflated.Length);
                            }
                            else
                            {
                                throw new InvalidDataException(
                                    $"Corrupt or invalid zlib block {blockIdx} in PSARC entry '{entry.Name}' (stored {zLen} bytes, expected {expectedBlockOut} bytes uncompressed).");
                            }
                        }
                    }
                }
                output.Flush();
                output.Seek(0, SeekOrigin.Begin);

                return output;
            }

            private static bool IsZlibHeader(byte[] data)
            {
                if (data == null || data.Length < 6)
                    return false;
                byte cmf = data[0];
                byte flg = data[1];
                // Valid RFC 1950 deflate header (CM=8, CINFO<=7, FCHECK mod 31 == 0)
                return (cmf & 0x0F) == 8 && (cmf >> 4) <= 7 && (((cmf << 8) | flg) % 31) == 0;
            }

            private static bool TryInflateZlib(byte[] compressed, out byte[] inflated)
            {
                try
                {
                    using (var src = new MemoryStream(compressed))
                    using (var zs = new ZLibStream(src, CompressionMode.Decompress))
                    using (var dst = new MemoryStream())
                    {
                        zs.CopyTo(dst);
                        inflated = dst.ToArray();
                        return inflated.Length > 0;
                    }
                }
                catch
                {
                    inflated = null;
                    return false;
                }
            }
        }
    }
}
