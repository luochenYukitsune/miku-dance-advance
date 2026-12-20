// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;

namespace Yukiori.Formats.Fbx;

internal sealed record FbxNode(string Name, object[] Values, params FbxNode[] Children)
{
    internal FbxNode One(string name)
    {
        FbxNode? found = null;
        foreach (var child in Children)
        {
            if (child.Name != name) continue;
            if (found != null) throw new InvalidDataException($"Duplicate FBX {Name}/{name}.");
            found = child;
        }
        return found ?? throw new InvalidDataException($"Missing FBX {Name}/{name}.");
    }

    internal T Value<T>(int index = 0) =>
        (uint)index < Values.Length && Values[index] is T value
            ? value : throw new InvalidDataException($"Invalid FBX {Name} property {index}.");

    internal void Only(params string[] names)
    {
        foreach (var child in Children)
            if (!names.Contains(child.Name, StringComparer.Ordinal))
                throw new NotSupportedException($"Unsupported FBX node under {Name}: {child.Name}.");
    }
}

// Absolute offsets are relative to the FBX payload, never to a caller's stream position.
internal static class FbxBinary
{
    internal const int MaxBytes = 64 * 1024 * 1024;
    internal const int MaxTextBytes = 4096;
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    private static ReadOnlySpan<byte> Magic => "Kaydara FBX Binary  \0\u001a\0"u8;
    private static ReadOnlySpan<byte> Footer => [0xf8, 0x5a, 0x8c, 0x6a, 0xde, 0xf5, 0xd9, 0x7e,
        0xec, 0xe9, 0x0c, 0xe3, 0x75, 0x8f, 0x29, 0x0b];

    internal static bool Wide(int version) => version switch
    {
        7400 => false,
        7500 => true,
        _ => throw new NotSupportedException($"Unsupported binary FBX version {version}.")
    };

    internal static void Write(Stream output, int version, FbxNode[] roots)
    {
        bool wide = Wide(version);
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Utf8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(version);
        var terminator = new byte[wide ? 25 : 13];
        foreach (var node in roots) WriteNode(node);
        writer.Write(terminator);
        writer.Write(new byte[] { 0xfa, 0xbc, 0xab, 0x09, 0xd0, 0xc8, 0xd4, 0x66,
                                  0xb1, 0x76, 0xfb, 0x83, 0x1c, 0xf7, 0x26, 0x7e });
        writer.Write(new byte[16 - buffer.Position % 16]);
        writer.Write(version);
        writer.Write(new byte[120]);
        writer.Write(Footer);
        if (buffer.Length > MaxBytes) throw new InvalidDataException("FBX exceeds output budget.");
        buffer.WriteTo(output);

        void Offset(long value)
        {
            if (wide) writer.Write(value);
            else writer.Write(checked((int)value));
        }

        void WriteNode(FbxNode node)
        {
            long start = buffer.Position;
            Offset(0);
            Offset(node.Values.Length);
            Offset(0);
            byte[] name = Utf8.GetBytes(node.Name);
            writer.Write(checked((byte)name.Length));
            writer.Write(name);
            long properties = buffer.Position;
            foreach (object value in node.Values)
            {
                switch (value)
                {
                    case int i: writer.Write((byte)'I'); writer.Write(i); break;
                    case long l: writer.Write((byte)'L'); writer.Write(l); break;
                    case double d: writer.Write((byte)'D'); writer.Write(d); break;
                    case bool b: writer.Write((byte)'C'); writer.Write(b); break;
                    case string s:
                        byte[] text = Utf8.GetBytes(s);
                        writer.Write((byte)'S'); writer.Write(text.Length); writer.Write(text);
                        break;
                    case int[] indices:
                        ArrayHeader('i', indices.Length, sizeof(int));
                        foreach (int i in indices) writer.Write(i);
                        break;
                    case double[] values:
                        ArrayHeader('d', values.Length, sizeof(double));
                        foreach (double d in values) writer.Write(d);
                        break;
                    default: throw new InvalidOperationException("Unexpected FBX property type.");
                }
            }
            long length = buffer.Position - properties;
            foreach (var child in node.Children) WriteNode(child);
            if (node.Children.Length != 0 || node.Values.Length == 0) writer.Write(terminator);
            long end = buffer.Position;
            buffer.Position = start;
            Offset(end);
            Offset(node.Values.Length);
            Offset(length);
            buffer.Position = end;
        }

        void ArrayHeader(char type, int count, int stride)
        {
            writer.Write((byte)type);
            writer.Write(count);
            writer.Write(0); // uncompressed
            writer.Write(checked(count * stride));
        }
    }

    internal static (int Version, FbxNode Root) Read(byte[] data)
    {
        if (!data.AsSpan().StartsWith(Magic)) throw new InvalidDataException("Expected binary FBX.");
        using var stream = new MemoryStream(data, writable: false);
        using var reader = new BinaryReader(stream, Utf8);
        stream.Position = Magic.Length;
        int version = reader.ReadInt32();
        bool wide = Wide(version);
        int header = wide ? 25 : 13;
        int nodes = 0;
        var roots = ReadList(data.Length, 0);
        // The footer ID is exporter-specific. Keep it with the source, never interpret it as a node.
        var tail = data.AsSpan((int)stream.Position);
        if (tail.Length is < 156 or > 176 || !tail.EndsWith(Footer)
            || System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(tail[^140..]) != version)
            throw new InvalidDataException("Invalid FBX footer.");
        return (version, new("Root", [], roots));

        long Offset() => wide ? reader.ReadInt64() : reader.ReadUInt32();

        FbxNode[] ReadList(long limit, int depth)
        {
            if (depth > 24) throw new InvalidDataException("FBX nesting limit exceeded.");
            List<FbxNode> result = [];
            while (limit - stream.Position >= header)
            {
                long end = Offset(), count = Offset(), bytes = Offset();
                int size = reader.ReadByte();
                if (end == 0 && count == 0 && bytes == 0 && size == 0)
                    return result.ToArray();
                if (++nodes > 32768 || size == 0 || end > limit || end < stream.Position + size ||
                    count is < 0 or > 32 || bytes < count || bytes > end - stream.Position - size)
                    throw new InvalidDataException("Invalid or oversized FBX node.");
                string name = Utf8.GetString(reader.ReadBytes(size));
                long stop = stream.Position + bytes;
                var properties = new object[count];
                for (int i = 0; i < count; i++) properties[i] = ReadProperty(stop);
                if (stream.Position != stop) throw new InvalidDataException("Invalid FBX property list size.");
                FbxNode[] children = stop == end ? [] : ReadList(end, depth + 1);
                if (stream.Position != end) throw new InvalidDataException("Invalid FBX end offset.");
                result.Add(new(name, properties, children));
            }
            throw new InvalidDataException("Missing FBX null record.");
        }

        object ReadProperty(long stop)
        {
            if (stream.Position >= stop) throw new InvalidDataException("Missing FBX property.");
            char type = (char)reader.ReadByte();
            switch (type)
            {
                case 'C': return reader.ReadBoolean();
                case 'I': return reader.ReadInt32();
                case 'L': return reader.ReadInt64();
                case 'D': return reader.ReadDouble();
                case 'S':
                case 'R':
                    int size = reader.ReadInt32();
                    if (size is < 0 or > MaxTextBytes || size > stop - stream.Position)
                        throw new InvalidDataException("Invalid FBX string or blob size.");
                    var raw = reader.ReadBytes(size);
                    return type == 'S' ? Utf8.GetString(raw) : raw;
                case 'd':
                case 'i':
                    int count = reader.ReadInt32(), encoding = reader.ReadInt32(), bytes = reader.ReadInt32();
                    int stride = type == 'i' ? sizeof(int) : sizeof(double);
                    if (encoding != 0) throw new NotSupportedException("Compressed FBX arrays are not supported.");
                    if (count < 0 || (long)count * stride != bytes || bytes > stop - stream.Position)
                        throw new InvalidDataException("Invalid FBX array length.");
                    if (type == 'i')
                    {
                        var ints = new int[count];
                        for (int i = 0; i < count; i++) ints[i] = reader.ReadInt32();
                        return ints;
                    }
                    var doubles = new double[count];
                    for (int i = 0; i < count; i++) doubles[i] = reader.ReadDouble();
                    return doubles;
                default: throw new NotSupportedException($"Unsupported FBX property code {(int)type}.");
            }
        }
    }
}
