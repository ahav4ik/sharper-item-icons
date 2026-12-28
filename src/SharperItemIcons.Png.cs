using System;
using System.IO;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using UnityEngine;

namespace Codex.Spt.SharperIcons
{
    public sealed partial class Plugin
    {
        // Only a managed copy of the RGBA pixels crosses the thread boundary.
        internal static byte[] EncodePng(Color32[] pixels, int width, int height)
        {
            if (width <= 0 || height <= 0 || width > MaximumIconEdge || height > MaximumIconEdge ||
                (long)width * height > PixelBudget || pixels.Length != width * height)
                throw new ArgumentException("Invalid thumbnail dimensions.");
            using var output = new MemoryStream();
            output.Write(new byte[] {137,80,78,71,13,10,26,10});
            Span<byte> header = stackalloc byte[13];
            header.Clear();
            BinaryPrimitives.WriteInt32BigEndian(header, width);
            BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
            header[8] = 8;
            header[9] = 6;
            Chunk(output, "IHDR"u8, header);
            using var compressed = new MemoryStream();
            using (var z = new ZLibStream(compressed, System.IO.Compression.CompressionLevel.Fastest, true))
            {
                var raw = MemoryMarshal.AsBytes(pixels.AsSpan());
                if (raw.Length != pixels.Length * 4) throw new InvalidDataException("Expected RGBA32 storage.");
                int stride = width * 4;
                // Unity stores rows from the bottom up. PNG starts with the top row.
                for (int y = height - 1; y >= 0; --y)
                {
                    z.WriteByte(0);
                    z.Write(raw.Slice(y * stride, stride));
                }
            }
            Chunk(output, "IDAT"u8, compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
            Chunk(output, "IEND"u8, ReadOnlySpan<byte>.Empty);
            return output.ToArray();
        }

        private static readonly uint[] CrcLookup = BuildCrcLookup();
        private static uint[] BuildCrcLookup()
        {
            var table = new uint[256];
            for (uint i = 0; i < table.Length; i++)
            {
                uint c = i;
                for (int bit = 0; bit < 8; bit++) c = (c >> 1) ^ ((c & 1) == 0 ? 0 : 0xedb88320u);
                table[i] = c;
            }
            return table;
        }

        private static void Chunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
        {
            Span<byte> buffer = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(buffer, data.Length);
            output.Write(buffer);
            output.Write(type);
            output.Write(data);
            uint crc = uint.MaxValue;
            foreach (byte b in type) crc = (crc >> 8) ^ CrcLookup[(crc ^ b) & 255];
            foreach (byte b in data) crc = (crc >> 8) ^ CrcLookup[(crc ^ b) & 255];
            BinaryPrimitives.WriteUInt32BigEndian(buffer, ~crc);
            output.Write(buffer);
        }
    }
}

