using System.Buffers.Binary;
using ImageMagick;
using ImageMagick.Configuration;
namespace Sem.Web.Runtime;

/// <summary>画像を受け付けられない理由。<see cref="Code"/> は固定語だけ（入力内容・例外本文・ファイル名を含めない）。</summary>
public sealed class ProfileImageException(string code, int status) : Exception("画像を処理できません。")
{
    /// <summary>format＝許可形式でない／decode＝壊れている・読み取れない／dimensions＝寸法・画素数の上限超過／output＝出力が上限を超える。</summary>
    public string Code { get; } = code;
    public int Status { get; } = status;
}

public sealed record ProfileImageOutput(byte[] Png, int Width, int Height);

/// <summary>
/// プロフィール画像の正規化（WP06 PR②）。Magick.NET（ImageMagick）で、許可形式（JPEG・PNG・GIF先頭フレーム・WebP）だけを読み、
/// EXIFの回転を適用してからメタデータを全削除し、中央を正方形に切り出して最大512×512のPNG（拡大しない）へ変換する。
/// デコード前に自前のヘッダー解析で形式・寸法・画素数を判定し、ImageMagick側にもポリシーとリソース制限を設定する（二重の防御）。
/// 入力・出力の画像バイト、ファイル名、例外本文は記録も返却もしない。
/// </summary>
public static class ProfileImageProcessor
{
    public const int MaxInputBytes = 10 * 1024 * 1024;
    public const int MaxOutputBytes = 1024 * 1024;
    public const int MaxEdge = 512;
    public const int MaxPixels = 24_000_000;
    public const int MaxDimension = 12_000;

    static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];

    static ProfileImageProcessor()
    {
        // ネイティブのコーダーを限定する（読み：JPEG・PNG・GIF・WebP、書き：PNGだけ）。delegate（外部コマンド）・その他のモジュールは全て拒否。
        var configuration = ConfigurationFiles.Default;
        configuration.Policy.Data = """
<?xml version="1.0"?>
<policymap>
  <policy domain="delegate" rights="none" pattern="*" />
  <policy domain="module" rights="none" pattern="*" />
  <policy domain="module" rights="read|write" pattern="{JPEG,PNG,GIF,WEBP}" />
  <policy domain="coder" rights="none" pattern="*" />
  <policy domain="coder" rights="read" pattern="{JPEG,GIF,WEBP}" />
  <policy domain="coder" rights="read|write" pattern="PNG" />
  <policy domain="resource" name="memory" value="256MiB" />
  <policy domain="resource" name="map" value="256MiB" />
  <policy domain="resource" name="disk" value="0" />
  <policy domain="resource" name="width" value="12000" />
  <policy domain="resource" name="height" value="12000" />
  <policy domain="resource" name="area" value="24000000" />
  <policy domain="resource" name="list-length" value="2" />
  <policy domain="resource" name="thread" value="2" />
  <policy domain="resource" name="time" value="12" />
  <policy domain="resource" name="max-profile-size" value="2MiB" />
</policymap>
""";
        MagickNET.Initialize(configuration);
        ResourceLimits.Memory = 256UL * 1024 * 1024;
        ResourceLimits.Disk = 0;
        ResourceLimits.Area = MaxPixels;
        ResourceLimits.Width = MaxDimension;
        ResourceLimits.Height = MaxDimension;
        ResourceLimits.ListLength = 2;
        ResourceLimits.Thread = 2;
        ResourceLimits.Time = 12;
        ResourceLimits.MaxProfileSize = 2UL * 1024 * 1024;
    }

    /// <summary>デコード前の検査：先頭バイトで形式を判別し、ヘッダーの寸法・画素数を判定する（ピクセルは展開しない）。</summary>
    public static MagickFormat Inspect(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 12) throw new ProfileImageException("decode", 400);
        MagickFormat format; (long W, long H)? size;
        if (bytes[..8].SequenceEqual(PngSignature)) { format = MagickFormat.Png; size = PngSize(bytes); }
        else if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) { format = MagickFormat.Jpeg; size = JpegSize(bytes); }
        else if (bytes[..6].SequenceEqual("GIF87a"u8) || bytes[..6].SequenceEqual("GIF89a"u8)) { format = MagickFormat.Gif; size = GifSize(bytes); }
        else if (bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8)) { format = MagickFormat.WebP; size = WebpSize(bytes); }
        else throw new ProfileImageException("format", 415);
        if (size is not { } s) throw new ProfileImageException("decode", 400);
        if (s.W < 1 || s.H < 1 || s.W > MaxDimension || s.H > MaxDimension || s.W * s.H > MaxPixels) throw new ProfileImageException("dimensions", 400);
        return format;
    }

    static (long, long)? PngSize(ReadOnlySpan<byte> b)
    {
        if (b.Length < 33 || !b.Slice(12, 4).SequenceEqual("IHDR"u8) || BinaryPrimitives.ReadUInt32BigEndian(b.Slice(8, 4)) != 13) return null;
        return (BinaryPrimitives.ReadUInt32BigEndian(b.Slice(16, 4)), BinaryPrimitives.ReadUInt32BigEndian(b.Slice(20, 4)));
    }

    static (long, long)? JpegSize(ReadOnlySpan<byte> b)
    {
        var i = 2;
        while (i + 4 <= b.Length)
        {
            if (b[i] != 0xFF) { i++; continue; }
            while (i < b.Length && b[i] == 0xFF) i++;
            if (i >= b.Length) return null;
            var marker = b[i++];
            if (marker is 0xD8 or 0x01 or >= 0xD0 and <= 0xD7 or 0x00) continue;
            if (marker is 0xD9 or 0xDA) return null; // SOFより前に画像データ／終端
            if (i + 2 > b.Length) return null;
            var length = BinaryPrimitives.ReadUInt16BigEndian(b.Slice(i, 2));
            if (length < 2) return null;
            if (marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC))
                return i + 7 <= b.Length ? (BinaryPrimitives.ReadUInt16BigEndian(b.Slice(i + 5, 2)), BinaryPrimitives.ReadUInt16BigEndian(b.Slice(i + 3, 2))) : null;
            i += length;
        }
        return null;
    }

    /// <summary>論理画面と、最初の画像記述子（先頭フレーム）の寸法の大きい方を返す。</summary>
    static (long, long)? GifSize(ReadOnlySpan<byte> b)
    {
        if (b.Length < 13) return null;
        long w = BinaryPrimitives.ReadUInt16LittleEndian(b.Slice(6, 2)), h = BinaryPrimitives.ReadUInt16LittleEndian(b.Slice(8, 2));
        var i = 13 + ((b[10] & 0x80) != 0 ? 3 * (1 << ((b[10] & 7) + 1)) : 0);
        while (i < b.Length)
        {
            if (b[i] == 0x2C)
            {
                if (i + 10 > b.Length) return null;
                return (Math.Max(w, BinaryPrimitives.ReadUInt16LittleEndian(b.Slice(i + 5, 2))), Math.Max(h, BinaryPrimitives.ReadUInt16LittleEndian(b.Slice(i + 7, 2))));
            }
            if (b[i] != 0x21) return null;
            i += 2; // 拡張ブロック：導入子＋ラベル。サブブロックを読み飛ばす。
            while (true)
            {
                if (i >= b.Length) return null;
                var size = b[i++];
                if (size == 0) break;
                i += size;
            }
        }
        return null;
    }

    static (long, long)? WebpSize(ReadOnlySpan<byte> b)
    {
        if (b.Length < 30) return null;
        var kind = b.Slice(12, 4);
        if (kind.SequenceEqual("VP8X"u8)) return (1 + (b[24] | b[25] << 8 | b[26] << 16), 1 + (b[27] | b[28] << 8 | b[29] << 16));
        if (kind.SequenceEqual("VP8L"u8))
        {
            if (b[20] != 0x2F) return null;
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(b.Slice(21, 4));
            return (1 + (bits & 0x3FFF), 1 + (bits >> 14 & 0x3FFF));
        }
        if (kind.SequenceEqual("VP8 "u8))
        {
            if (b[23] != 0x9D || b[24] != 0x01 || b[25] != 0x2A) return null;
            return (BinaryPrimitives.ReadUInt16LittleEndian(b.Slice(26, 2)) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(b.Slice(28, 2)) & 0x3FFF);
        }
        return null;
    }

    /// <summary>変換する（CPUを使うため、呼び出し側が <c>Task.Run</c> とゲートで囲む）。失敗は固定コードの <see cref="ProfileImageException"/> だけ。</summary>
    public static ProfileImageOutput Convert(byte[] input, int maxOutputBytes = MaxOutputBytes)
    {
        var format = Inspect(input);
        try
        {
            using var image = new MagickImage();
            // 途中で切れた・破損した画像は、ImageMagickが警告（Corrupt）だけで部分的に読めてしまうことがある。破損の警告は失敗として扱う。
            var corrupt = false;
            image.Warning += (_, e) => { if (e.Exception is MagickCorruptImageWarningException) corrupt = true; };
            // 先頭フレームだけを、検査済みの形式として読む（形式の自動判別・擬似形式は使わない）。
            image.Read(input, new MagickReadSettings { Format = format, FrameIndex = 0, FrameCount = 1 });
            if (corrupt || image.Format != format) throw new ProfileImageException("decode", 400);
            image.AutoOrient(); // EXIFの回転を先に適用してから、メタデータを全て消す。
            var side = Math.Min(image.Width, image.Height);
            if (image.Width != image.Height) image.Crop(new MagickGeometry((int)((image.Width - side) / 2), (int)((image.Height - side) / 2), side, side));
            image.ResetPage();
            if (side > MaxEdge) image.Resize(new MagickGeometry(MaxEdge, MaxEdge) { IgnoreAspectRatio = true });
            image.Strip();
            var width = checked((int)image.Width); var height = checked((int)image.Height);
            if (width < 1 || height < 1 || width > MaxEdge || height > MaxEdge) throw new ProfileImageException("decode", 400);
            image.Format = MagickFormat.Png;
            image.Settings.SetDefine("png:compression-level", "9");
            image.Settings.SetDefine("png:exclude-chunk", "all");
            // 1MiBを超えたら圧縮条件を強める（256色→64色）。それでも超えれば拒否する。
            foreach (var colors in new uint?[] { null, 256, 64 })
            {
                if (colors is { } c) image.Quantize(new QuantizeSettings { Colors = c, DitherMethod = DitherMethod.FloydSteinberg });
                var png = EssentialChunks(image.ToByteArray(MagickFormat.Png));
                if (png.Length <= maxOutputBytes) return new ProfileImageOutput(png, width, height);
            }
            throw new ProfileImageException("output", 400);
        }
        catch (MagickException) { throw new ProfileImageException("decode", 400); }
        catch (OverflowException) { throw new ProfileImageException("dimensions", 400); }
    }

    /// <summary>出力PNGから、描画に必要なチャンク（IHDR・PLTE・tRNS・IDAT・IEND）以外を取り除く。日時・テキスト・色空間等の補助チャンクを残さない。</summary>
    public static byte[] EssentialChunks(byte[] png)
    {
        if (png.Length < 33 || !png.AsSpan(0, 8).SequenceEqual(PngSignature)) throw new ProfileImageException("decode", 400);
        using var output = new MemoryStream(png.Length);
        output.Write(png, 0, 8);
        var offset = 8; var ended = false;
        while (offset + 12 <= png.Length && !ended)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset, 4));
            if (length > int.MaxValue || offset + 12L + length > png.Length) throw new ProfileImageException("decode", 400);
            var type = png.AsSpan(offset + 4, 4);
            if (type.SequenceEqual("IHDR"u8) || type.SequenceEqual("PLTE"u8) || type.SequenceEqual("tRNS"u8) || type.SequenceEqual("IDAT"u8) || type.SequenceEqual("IEND"u8))
                output.Write(png, offset, 12 + (int)length);
            ended = type.SequenceEqual("IEND"u8);
            offset += 12 + (int)length;
        }
        if (!ended) throw new ProfileImageException("decode", 400);
        return output.ToArray();
    }
}
