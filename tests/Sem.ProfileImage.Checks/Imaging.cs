using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

/// <summary>検査用の合成画像を作る小さなPNG符号化器と、バイト列の加工。実写真・外部ファイルは使わない。</summary>
static class Imaging
{
    static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n => { var c = (uint)n; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; return c; }).ToArray();
    static uint Crc(ReadOnlySpan<byte> data) { var c = 0xFFFFFFFFu; foreach (var b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8); return c ^ 0xFFFFFFFFu; }
    public static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];

    public static byte[] Chunk(string type, byte[] data)
    {
        var o = new byte[12 + data.Length];
        BinaryPrimitives.WriteUInt32BigEndian(o, (uint)data.Length);
        Encoding.ASCII.GetBytes(type, o.AsSpan(4, 4));
        data.CopyTo(o, 8);
        BinaryPrimitives.WriteUInt32BigEndian(o.AsSpan(8 + data.Length), Crc(o.AsSpan(4, 4 + data.Length)));
        return o;
    }

    static byte[] Ihdr(uint w, uint h, byte colorType)
    {
        var d = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(d, w); BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(4), h);
        d[8] = 8; d[9] = colorType;
        return d;
    }

    /// <summary>RGB／RGBAのPNG。<paramref name="extra"/> はIHDRの直後に入れる補助チャンク（テキスト等）。</summary>
    public static byte[] Png(int w, int h, Func<int, int, (byte R, byte G, byte B, byte A)> px, bool rgba = false, params (string Type, byte[] Data)[] extra)
    {
        var bpp = rgba ? 4 : 3;
        var raw = new byte[h * (1 + w * bpp)];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var (r, g, b, a) = px(x, y); var o = y * (1 + w * bpp) + 1 + x * bpp;
                raw[o] = r; raw[o + 1] = g; raw[o + 2] = b; if (rgba) raw[o + 3] = a;
            }
        using var z = new MemoryStream();
        using (var zs = new ZLibStream(z, CompressionLevel.Optimal, true)) zs.Write(raw);
        using var o2 = new MemoryStream();
        o2.Write(PngSignature);
        o2.Write(Chunk("IHDR", Ihdr((uint)w, (uint)h, (byte)(rgba ? 6 : 2))));
        foreach (var (type, data) in extra) o2.Write(Chunk(type, data));
        o2.Write(Chunk("IDAT", z.ToArray()));
        o2.Write(Chunk("IEND", []));
        return o2.ToArray();
    }

    public static byte[] Solid(int w, int h, byte r, byte g, byte b) => Png(w, h, (_, _) => (r, g, b, 255));

    /// <summary>1MiBを超える出力になる、乱数のRGBA 512x512（乱数は固定シード。256色へ量子化すると収まる）。</summary>
    public static byte[] Noise(int w, int h, int seed = 1)
    {
        var rng = new Random(seed); var buffer = new byte[4];
        return Png(w, h, (_, _) => { rng.NextBytes(buffer); return (buffer[0], buffer[1], buffer[2], buffer[3]); }, rgba: true);
    }

    /// <summary>ヘッダーだけの（画素データを持たない）PNG。寸法を偽ったピクセル爆弾の検査用。</summary>
    public static byte[] PngHeaderOnly(uint w, uint h)
    {
        using var o = new MemoryStream();
        o.Write(PngSignature); o.Write(Chunk("IHDR", Ihdr(w, h, 2))); o.Write(Chunk("IEND", []));
        return o.ToArray();
    }

    public static string[] ChunkTypes(byte[] png)
    {
        var types = new List<string>(); var offset = 8;
        while (offset + 12 <= png.Length)
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset, 4));
            types.Add(Encoding.ASCII.GetString(png, offset + 4, 4));
            offset += 12 + length;
        }
        return types.ToArray();
    }

    public static (int W, int H) PngSize(byte[] png) => ((int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16, 4)), (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20, 4)));

    public static (byte R, byte G, byte B, byte A) Pixel(byte[] png, int x, int y)
    {
        using var image = new ImageMagick.MagickImage(png);
        var c = image.GetPixels().GetPixel(x, y).ToColor()!;
        return (c.R, c.G, c.B, c.A);
    }

    public static bool Near((byte R, byte G, byte B, byte A) p, (int R, int G, int B) e, int tolerance = 40) =>
        Math.Abs(p.R - e.R) <= tolerance && Math.Abs(p.G - e.G) <= tolerance && Math.Abs(p.B - e.B) <= tolerance;

    public static bool Contains(byte[] haystack, string needle) => haystack.AsSpan().IndexOf(Encoding.UTF8.GetBytes(needle)) >= 0;

    /// <summary>JPEGのSOF（FFC0／FFC2）の寸法を書き換える。</summary>
    public static byte[] PatchJpegSize(byte[] jpeg, ushort w, ushort h)
    {
        var copy = (byte[])jpeg.Clone();
        for (var i = 2; i + 9 < copy.Length; i++)
            if (copy[i] == 0xFF && copy[i + 1] is 0xC0 or 0xC2) { BinaryPrimitives.WriteUInt16BigEndian(copy.AsSpan(i + 5, 2), h); BinaryPrimitives.WriteUInt16BigEndian(copy.AsSpan(i + 7, 2), w); return copy; }
        throw new InvalidOperationException("検査の前提：SOFが無い");
    }

    /// <summary>GIFの論理画面の寸法を書き換える。</summary>
    public static byte[] PatchGifScreen(byte[] gif, ushort w, ushort h)
    {
        var copy = (byte[])gif.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(6, 2), w); BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(8, 2), h);
        return copy;
    }

    /// <summary>論理画面は小さいまま、先頭フレーム（最初の画像記述子）だけ巨大な寸法を宣言するGIF。</summary>
    public static byte[] GifHugeFrame(ushort frameW, ushort frameH)
    {
        var b = new List<byte>();
        b.AddRange("GIF89a"u8.ToArray());
        b.AddRange([10, 0, 10, 0, 0x00, 0, 0]);               // 論理画面 10x10、グローバルカラーテーブル無し
        b.Add(0x2C); b.AddRange([0, 0, 0, 0]);               // 画像記述子（位置0,0）
        b.AddRange([(byte)(frameW & 0xFF), (byte)(frameW >> 8), (byte)(frameH & 0xFF), (byte)(frameH >> 8)]);
        b.AddRange([0x00, 0x02, 0x02, 0x44, 0x01, 0x00, 0x3B]);
        return b.ToArray();
    }

    /// <summary>WebP（可逆）の寸法フィールドを書き換える（VP8L：幅-1・高さ-1の各14ビット）。</summary>
    public static byte[] PatchWebpLosslessSize(byte[] webp, int w, int h)
    {
        var copy = (byte[])webp.Clone();
        if (!copy.AsSpan(12, 4).SequenceEqual("VP8L"u8)) throw new InvalidOperationException("検査の前提：VP8Lでない");
        var bits = BinaryPrimitives.ReadUInt32LittleEndian(copy.AsSpan(21, 4));
        bits = bits & ~0xFFFFFFFu | (uint)(w - 1) & 0x3FFF | ((uint)(h - 1) & 0x3FFF) << 14;
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(21, 4), bits);
        return copy;
    }

    public static byte[] Pad(byte[] head, int total) { var o = new byte[Math.Max(total, head.Length)]; head.CopyTo(o, 0); return o; }
}
