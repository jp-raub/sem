// 保全済み旧mainからモデル宣言のみを抽出。サービス・画面・起動処理は含めない。
using System.Text.Json.Serialization;
namespace Sem.Web.Core;

/// <summary>Optional personal appearance layer owned only by the referenced account.</summary>
public sealed class UserThemePreference
{
    public string UserId { get; set; } = "";
    public string? ThemeId { get; set; }
    public int? Mode { get; set; }
    /// <summary>画面デザイン（null=継承、0=A やわらか、1=B クリーン、2=C トーナル、3=D 角なし）。</summary>
    public int? Style { get; set; }
    /// <summary>利用者が書いたCSSの上書き（最大16384文字。保存前にサーバーが危険な記法を拒否済み。null=なし）。</summary>
    public string? CustomCss { get; set; }
    /// <summary>CSSの上書きを適用するか。無効にしても本文は残す（直して再び有効にできる）。</summary>
    public bool CustomCssEnabled { get; set; }
    /// <summary>表の行の高さ（compact／standard／comfortable。null=未設定＝標準）。アカウントに保存し、どの端末でも同じにする。値の検査はサーバーが行う。</summary>
    public string? TableDensity { get; set; }
    public long RowVersion { get; set; }
}


/// <summary>Optional appearance layer for one session event.</summary>
public sealed class EventThemePreference
{
    public string EventId { get; set; } = "";
    public string? ThemeId { get; set; }
    public int? Mode { get; set; }
    public long RowVersion { get; set; }
}


/// <summary>Optional site-wide appearance layer; only the row with Id 1 is valid.</summary>
public sealed class SiteThemePreference
{
    public int Id { get; set; } = 1;
    public string? ThemeId { get; set; }
    public int? Mode { get; set; }
    /// <summary>サイト既定の画面デザイン（null=やわらか、0=A やわらか、1=B クリーン、2=C トーナル、3=D 角なし）。</summary>
    public int? Style { get; set; }
    /// <summary>利用者が書いたCSSの上書き（最大16384文字。保存前にサーバーが危険な記法を拒否済み。null=なし）。</summary>
    public string? CustomCss { get; set; }
    /// <summary>CSSの上書きを適用するか。無効にしても本文は残す（直して再び有効にできる）。</summary>
    public bool CustomCssEnabled { get; set; }
    public long RowVersion { get; set; }
}
