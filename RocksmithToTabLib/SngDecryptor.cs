using System;
using System.IO;
using System.Security.Cryptography;
using MiscUtil.Conversion;
using MiscUtil.IO;
using RocksmithToolkitLib;
using zlib;

namespace RocksmithToTabLib
{
    internal static class SngDecryptor
    {
        private static readonly byte[] SngKeyMac = new byte[32]
        {
            0x98, 0x21, 0x33, 0x0E, 0x34, 0xB9, 0x1F, 0x70,
            0xD0, 0xA4, 0x8C, 0xBD, 0x62, 0x59, 0x93, 0x12,
            0x69, 0x70, 0xCE, 0xA0, 0x91, 0x92, 0xC0, 0xE6,
            0xCD, 0xA6, 0x76, 0xCC, 0x98, 0x38, 0x28, 0x9D
        };

        private static readonly byte[] SngKeyPc = new byte[32]
        {
            0xCB, 0x64, 0x8D, 0xF3, 0xD1, 0x2A, 0x16, 0xBF,
            0x71, 0x70, 0x14, 0x14, 0xE6, 0x96, 0x19, 0xEC,
            0x17, 0x1C, 0xCA, 0x5D, 0x2A, 0x14, 0x2E, 0x3E,
            0x59, 0xDE, 0x7A, 0xDD, 0xA1, 0x8A, 0x3A, 0x30
        };

        public static void UnpackSng(Stream input, Stream output, Platform platform)
        {
            EndianBitConverter conv = platform.GetBitConverter;

            using (var decrypted = new MemoryStream())
            using (var reader = new EndianBinaryReader(conv, decrypted))
            {
                var key = GetKey(platform);
                if (key != null)
                {
                    DecryptSngData(input, decrypted, key, conv);
                }
                else
                {
                    input.CopyTo(decrypted);
                    decrypted.Seek(8, SeekOrigin.Begin);
                }

                reader.ReadUInt32();
                int b0 = decrypted.ReadByte();
                int b1 = decrypted.ReadByte();
                decrypted.Position -= 2;

                // Accept all valid RFC 1950 zlib headers (0x7801, 0x785E, 0x789C, 0x78DA, etc.)
                if (b0 >= 0 && b1 >= 0 && IsZlibHeader((byte)b0, (byte)b1))
                {
                    Unzip(decrypted, output, false);
                }
                else
                {
                    decrypted.CopyTo(output);
                }
            }
        }

        internal static bool IsZlibHeader(byte cmf, byte flg)
        {
            return (cmf & 0x0F) == 8 && (cmf >> 4) <= 7 && (((cmf << 8) | flg) % 31) == 0;
        }

        private static byte[] GetKey(Platform platform)
        {
            switch (platform.platform)
            {
                case GamePlatform.Mac:
                    return SngKeyMac;
                case GamePlatform.Pc:
                    return SngKeyPc;
                default:
                    return null;
            }
        }

        private static void DecryptSngData(Stream input, Stream output, byte[] key, EndianBitConverter conv)
        {
            var reader = new EndianBinaryReader(conv, input);
            if (0x4A != reader.ReadUInt32())
                throw new InvalidDataException("This is not a valid SNG file.");

            // Skip platform header.
            reader.ReadBytes(4);
            byte[] iv = reader.ReadBytes(16);

            using (var aes = Aes.Create())
            {
                InitSymmetric(aes, key, CipherMode.CFB);
                aes.IV = iv;

                var buffer = new byte[16];
                long len = input.Length - input.Position;
                for (long i = 0; i < len; i += buffer.Length)
                {
                    using (ICryptoTransform transform = aes.CreateDecryptor())
                    using (var cs = new CryptoStream(output, transform, CryptoStreamMode.Write, true))
                    {
                        int bytesRead = input.Read(buffer, 0, buffer.Length);
                        cs.Write(buffer, 0, bytesRead);

                        int pad = buffer.Length - bytesRead;
                        if (pad > 0)
                            cs.Write(new byte[pad], 0, pad);

                        cs.Flush();
                    }

                    for (int j = aes.IV.Length - 1; j >= 0; --j)
                    {
                        iv[j]++;
                        if (iv[j] != 0)
                            break;
                    }
                    aes.IV = iv;
                }

                output.SetLength(input.Length - (iv.Length + 8));
            }

            output.Flush();
            output.Seek(0, SeekOrigin.Begin);
        }

        private static void InitSymmetric(SymmetricAlgorithm algorithm, byte[] key, CipherMode cipher)
        {
            algorithm.Padding = PaddingMode.None;
            algorithm.Mode = cipher;
            algorithm.BlockSize = 128;
            algorithm.FeedbackSize = 128;
            algorithm.IV = new byte[16];
            algorithm.Key = key;
        }

        private static void Unzip(Stream input, Stream output, bool rewind)
        {
            int len;
            var buffer = new byte[65536];
            var zInput = new ZInputStream(input);

            while ((len = zInput.read(buffer, 0, buffer.Length)) > 0)
                output.Write(buffer, 0, len);

            zInput.Close();

            if (rewind)
            {
                output.Position = 0;
                output.Flush();
            }
        }
    }
}
