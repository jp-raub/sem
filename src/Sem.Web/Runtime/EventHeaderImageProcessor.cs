using ImageMagick;
namespace Sem.Web.Runtime;

public sealed record EventHeaderImageOutput(byte[] Png, int Width, int Height);

/// <summary>
/// イベントのヘッダー画像の正規化。入力は最大10MiB（JPEG・PNG・GIF先頭フレーム・WebP）、出力は長辺1600px以下・1MiB以下のPNGだけ。
/// 形式・寸法・画素数の事前検査とImageMagickのポリシー・資源制限は <see cref="ProfileImageProcessor"/> と同じ（二重の防御）。
/// プロフィール画像と違い、切り出さず縦横比を保つ。EXIFの回転を適用してからメタデータを全削除し、拡大しない。
/// 出力が1MiBを超えるときは、色数（256→64色）、それでも超えるときは長辺（1200→800px）を段階的に下げ、最後まで超えれば拒否する。
/// 入力・出力の画像バイト、ファイル名、例外本文は記録も返却もしない。
/// </summary>
public static class EventHeaderImageProcessor
{
    public const int MaxInputBytes = ProfileImageProcessor.MaxInputBytes;
    public const int MaxOutputBytes = ProfileImageProcessor.MaxOutputBytes;
    public const int MaxEdge = 1600;
    static readonly uint[] Edges = [MaxEdge, 1200, 800];

    /// <summary>変換する（CPUを使うため、呼び出し側が <c>Task.Run</c> とゲートで囲む）。失敗は固定コードの <see cref="ProfileImageException"/> だけ。</summary>
    public static EventHeaderImageOutput Convert(byte[] input, int maxOutputBytes = MaxOutputBytes)
    {
        var format = ProfileImageProcessor.Inspect(input);
        try
        {
            using var source = new MagickImage();
            var corrupt = false;
            source.Warning += (_, e) => { if (e.Exception is MagickCorruptImageWarningException) corrupt = true; };
            source.Read(input, new MagickReadSettings { Format = format, FrameIndex = 0, FrameCount = 1 });
            if (corrupt || source.Format != format) throw new ProfileImageException("decode", 400);
            source.AutoOrient();
            source.ResetPage();
            source.Strip();
            foreach (var edge in Edges)
            {
                using var image = (MagickImage)source.Clone();
                if (Math.Max(image.Width, image.Height) > edge) image.Resize(new MagickGeometry(edge, edge)); // 縦横比を保つ（枠に収める）
                var width = checked((int)image.Width); var height = checked((int)image.Height);
                if (width < 1 || height < 1 || width > MaxEdge || height > MaxEdge) throw new ProfileImageException("decode", 400);
                image.Format = MagickFormat.Png;
                image.Settings.SetDefine("png:compression-level", "9");
                image.Settings.SetDefine("png:exclude-chunk", "all");
                foreach (var colors in new uint?[] { null, 256, 64 })
                {
                    if (colors is { } c) image.Quantize(new QuantizeSettings { Colors = c, DitherMethod = DitherMethod.FloydSteinberg });
                    var png = ProfileImageProcessor.EssentialChunks(image.ToByteArray(MagickFormat.Png));
                    if (png.Length <= maxOutputBytes) return new EventHeaderImageOutput(png, width, height);
                }
                if (Math.Max(width, height) < edge) break; // 既に枠より小さい画像は、縮小しても同じ結果になる
            }
            throw new ProfileImageException("output", 400);
        }
        catch (MagickException) { throw new ProfileImageException("decode", 400); }
        catch (OverflowException) { throw new ProfileImageException("dimensions", 400); }
    }
}
