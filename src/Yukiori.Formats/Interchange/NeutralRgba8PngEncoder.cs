// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.IO.Compression;

namespace Yukiori.Formats.Interchange;

/// <summary>Pure-BCL 8-bit RGBA PNG encoder shared by neutral mesh interchange converters.</summary>
public static class NeutralRgba8PngEncoder
{
    /// <summary>Encodes tightly packed 8-bit RGBA pixel data into a standard PNG byte array.</summary>
    public static byte[] Encode(int width, int height, ReadOnlySpan<byte> rgba)
    {
        if (width < 1)
            throw new ArgumentOutOfRangeException(nameof(width), "PNG width must be at least 1.");
        if (height < 1)
            throw new ArgumentOutOfRangeException(nameof(height), "PNG height must be at least 1.");

        long expectedBytes = (long)width * height * 4;
        if (rgba.Length != expectedBytes)
            throw new ArgumentException($"RGBA8 buffer length {rgba.Length} does not match expected {expectedBytes} bytes for {width}x{height}.", nameof(rgba));

        using var output = new MemoryStream();
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 8; // bit depth
        header[9] = 6; // color type: RGBA
        header[10] = 0; // compression method: deflate
        header[11] = 0; // filter method: adaptive
        header[12] = 0; // interlace method: none
        WriteChunk(output, "IHDR"u8, header);
        WriteChunk(output, "sRGB"u8, [0]);

        using (var idatBuffer = new MemoryStream())
        {
            using (var zlib = new ZLibStream(idatBuffer, CompressionLevel.Optimal, leaveOpen: true))
            {
                int rowBytes = width * 4;
                Span<byte> filterByte = [0];
                for (int y = 0; y < height; y++)
                {
                    zlib.Write(filterByte);
                    zlib.Write(rgba.Slice(y * rowBytes, rowBytes));
                }
            }
            WriteChunk(output, "IDAT"u8, idatBuffer.GetBuffer().AsSpan(0, (int)idatBuffer.Length));
        }

        WriteChunk(output, "IEND"u8, []);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> intBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(intBuf, data.Length);
        output.Write(intBuf);
        output.Write(type);
        output.Write(data);
        uint crc = uint.MaxValue;
        foreach (byte b in type) crc = UpdateCrc(crc, b);
        foreach (byte b in data) crc = UpdateCrc(crc, b);
        BinaryPrimitives.WriteUInt32BigEndian(intBuf, ~crc);
        output.Write(intBuf);
    }

    private static uint UpdateCrc(uint crc, byte value)
    {
        crc ^= value;
        for (int bit = 0; bit < 8; bit++)
            crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        return crc;
    }
}
