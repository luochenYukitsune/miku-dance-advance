// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.IO;
using System.Numerics;
using System.Text;

namespace CpuSample;

// 仅使用 BCL 独立写入二进制。无产品 Writer、外部资产或测试辅助库。
internal static class Fixtures
{
    private static byte[] Encode(Action<BinaryWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var w = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
            write(w);
        return buffer.ToArray();
    }

    public static byte[] Pmx() => Encode(w =>
    {
        void Text(string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            w.Write(bytes.Length);
            w.Write(bytes);
        }
        void Floats(params float[] values)
        {
            foreach (float value in values) w.Write(value);
        }

        w.Write("PMX "u8);
        w.Write(2.0f);
        w.Write(new byte[] { 8, 1, 0, 1, 1, 1, 1, 1, 1 }); // UTF-8，无扩展 UV，单字节索引
        Text("F"); Text(""); Text(""); Text("");
        w.Write(3);
        foreach (var p in new[] { Vector3.Zero, Vector3.UnitX, new Vector3(0, 2, 0) })
        {
            Floats(p.X, p.Y, p.Z, 0, 0, 1, 0, 0);
            w.Write((byte)0); w.Write((byte)0); // BDEF1，root
            w.Write(1f);
        }
        w.Write(3); w.Write(new byte[] { 0, 1, 2 });
        w.Write(0); // 贴图
        w.Write(1);
        Text("mat"); Text("");
        Floats(1, 1, 1, 1, 0, 0, 0, 1, 0, 0, 0);
        w.Write((byte)0x10); // 描边
        Floats(0, 0, 0, 1, 1);
        w.Write(new byte[] { 255, 255, 0, 0, 255 }); // 无漫反射、球面或 Toon 贴图
        Text(""); w.Write(3);

        w.Write(1);
        Text("root"); Text("");
        Floats(0, 0, 0);
        w.Write((sbyte)-1); w.Write(0); w.Write((ushort)0x001e);
        Floats(0, 1, 0);

        w.Write(2);
        Text("lift"); Text("");
        w.Write((byte)4); w.Write((byte)1); w.Write(1);
        w.Write((byte)0); Floats(0, 4, 0);
        Text("tint"); Text("");
        w.Write((byte)4); w.Write((byte)8); w.Write(1);
        w.Write((byte)0); w.Write((byte)1); // 材质 0，加法
        Floats(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        Floats(1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0);

        w.Write(0); w.Write(0); w.Write(0); // 显示组、刚体、关节
    });

    private readonly record struct Bone(uint Frame, Vector3 Position, string Name = "root", bool Rotate = false);
    private readonly record struct Morph(string Name, uint Frame, float Weight);

    private static byte[] Vmd(Bone[] bones, Morph[] morphs, (uint Frame, bool Show)[] visibility) => Encode(w =>
    {
        void Fixed(string text, int width)
        {
            byte[] field = new byte[width];
            Encoding.ASCII.GetBytes(text, field);
            w.Write(field);
        }

        Fixed("Vocaloid Motion Data 0002", 30);
        Fixed("F", 20);
        w.Write(bones.Length);
        foreach (var key in bones)
        {
            Fixed(key.Name, 15);
            w.Write(key.Frame);
            w.Write(key.Position.X); w.Write(key.Position.Y); w.Write(key.Position.Z);
            var q = key.Rotate ? new Quaternion(.5f, .5f, .5f, .5f) : Quaternion.Identity;
            w.Write(q.X); w.Write(q.Y); w.Write(q.Z); w.Write(q.W);
            // 四通道共用直线控制点，后续三个区块按 VMD 格式各左移一字节。
            byte[] curve = [20,20,20,20, 20,20,20,20, 107,107,107,107, 107,107,107,107, 0,0,0];
            for (int i = 0; i < 4; i++) w.Write(curve, i, 16);
        }
        w.Write(morphs.Length);
        foreach (var key in morphs)
        {
            Fixed(key.Name, 15);
            w.Write(key.Frame);
            w.Write(key.Weight);
        }
        w.Write(0); w.Write(0); w.Write(0); // 镜头、灯光、自阴影
        w.Write(visibility.Length);
        foreach (var key in visibility)
        {
            w.Write(key.Frame);
            w.Write(key.Show);
            w.Write(0); // 无 IK 开关
        }
    });

    public static byte[] A() => Vmd(
        [new(0, Vector3.Zero), new(4, new(8, 0, 0))],
        [new("lift", 0, 0), new("lift", 4, 1), new("tint", 0, 1), new("tint", 4, 0)],
        [(0, true), (1, false), (3, true)]);

    public static byte[] B() => Vmd([new(0, Vector3.Zero), new(8, new(0, 8, 0))], [], []);
    public static byte[] Empty() => Vmd([], [], []);
    public static byte[] NoMatch() => Vmd([new(0, Vector3.Zero, "ROOT")], [], []);
    public static byte[] Rotated() => Vmd([new(0, new(1, 2, 3), Rotate: true)], [], []);
    public static byte[] Duplicate() => Vmd(
        [new(0, new(9, 0, 0)), new(0, new(2, 0, 0)), new(7, Vector3.Zero, "other")],
        [new("lift", 0, 1), new("lift", 0, .25f)], []);

    // 第 0 帧有效。第 1 帧权重合法且有限，乘以 PMX 的 4 后溢出，故障发生在求值阶段。
    public static byte[] Overflow() => Vmd([], [new("lift", 0, 0), new("lift", 1, float.MaxValue)], []);
}
