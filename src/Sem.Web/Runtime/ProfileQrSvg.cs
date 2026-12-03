using System.Globalization;
using System.Text;
using Net.Codecrete.QrCodeGenerator;
namespace Sem.Web.Runtime;

/// <summary>
/// プロフィールQRのSVG生成（WP07 PR①）。QRライブラリ（Net.Codecrete.QrCodeGenerator）を使うのは<c>ProfileQr*.cs</c>だけ（静的検査で固定）。
/// 受付QR（WP19）も同じ生成を使う（<c>label</c> は固定語だけ。入力由来の文字列は渡さない）。出力は固定構造：白背景の矩形と、黒モジュールを1本のpathへまとめたもの。入力文字列はQRのモジュールにだけ反映され、SVGの文字列としては出さない。
/// スクリプト・リンク・イベント属性・外部参照を含まない。誤り訂正は Quartile（M以上）、余白は4モジュール。
/// </summary>
public static class ProfileQrSvg
{
    const int Border = 4;

    public static string Create(string text, string label = "プロフィールQR")
    {
        var qr = QrCode.EncodeText(text, QrCode.Ecc.Quartile);
        var size = qr.Size + Border * 2;
        var path = new StringBuilder();
        for (var y = 0; y < qr.Size; y++)
        {
            for (var x = 0; x < qr.Size; x++)
            {
                if (!qr.GetModule(x, y)) continue;
                var start = x;
                while (x + 1 < qr.Size && qr.GetModule(x + 1, y)) x++;
                path.Append(CultureInfo.InvariantCulture, $"M{start + Border} {y + Border}h{x - start + 1}v1h-{x - start + 1}z");
            }
        }
        var n = size.ToString(CultureInfo.InvariantCulture);
        return $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {n} {n}\" width=\"{n}\" height=\"{n}\" role=\"img\" aria-label=\"{label}\" shape-rendering=\"crispEdges\">" +
               $"<rect width=\"{n}\" height=\"{n}\" fill=\"#ffffff\"/><path d=\"{path}\" fill=\"#000000\"/></svg>";
    }
}
