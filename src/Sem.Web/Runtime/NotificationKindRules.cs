namespace Sem.Web.Runtime;

/// <summary>通知の種類の分類（設定画面の見出し）。</summary>
public enum NotificationCategory { Event, Registration, Account, Admin, Service }

/// <summary>
/// 通知の1種類の性質。決定（QNT2・6・11・12・13・15）をコードの1か所にまとめる。
/// <c>PushOnly</c>＝メールの選択肢がない（開催・曲準備・曲開始・進行開始。QNT6）。<c>MailForced</c>＝メールを外せない（本人確認・安全に関わるもの）。
/// <c>AllowNone</c>＝メール・プッシュを両方オフにできる（日次ダイジェスト。QNT41＝A：いまメールで受け取る人はメールのまま、プッシュは本人がオンにしたときだけ。従来の「受け取らない」を残す）。<c>OwnActionResult</c>＝本人の操作の結果（既定で使える手段をすべてオン。QNT13）。<c>DefaultLeadMinutes</c>＝「何分前」がある種類の既定（なければ null）。
/// </summary>
public sealed record NotificationKindInfo(string Id, NotificationCategory Category, string Name, bool PushOnly = false, bool MailForced = false, bool OwnActionResult = false, int? DefaultLeadMinutes = null, bool AllowNone = false);

/// <summary>本人の保存済みの設定（行なしは null）。</summary>
public sealed record NotificationKindSavedSetting(bool Mail, bool Push, int? LeadMinutes);

/// <summary>画面・送信側が使う実効値。<c>Mail</c>・<c>Push</c> は実際に使う手段、<c>MailCanChange</c>・<c>PushCanChange</c> は本人が切り替えられるか、<c>Notice</c> は画面に出す固定の理由。</summary>
public sealed record NotificationKindEffective(string Id, bool Mail, bool Push, bool MailCanChange, bool PushCanChange, int? LeadMinutes, string? Notice);

public static class NotificationKindRules
{
    public const int MinLeadMinutes = 1, MaxLeadMinutes = 1440;
    public const string PushUnavailableNotice = "プッシュ通知が使えないため、メールで届きます。プッシュを有効にすると、設定どおりに戻ります。";

    /// <summary>現在の通知の種類（既存の送信元に対応するもの）。Notion「通知の種類定義」の残りは、送信側を足すPRで追加する。</summary>
    public static readonly IReadOnlyList<NotificationKindInfo> All =
    [
        new("opening", NotificationCategory.Event, "イベントの開催", PushOnly: true, DefaultLeadMinutes: 120),
        new("preparation", NotificationCategory.Event, "曲の準備", PushOnly: true, DefaultLeadMinutes: 10),
        new("part-start", NotificationCategory.Event, "曲の開始", PushOnly: true, DefaultLeadMinutes: 5),
        new("progress-start", NotificationCategory.Event, "進行の開始", PushOnly: true, DefaultLeadMinutes: 5),
        new("registration", NotificationCategory.Registration, "参加の確定・解除", OwnActionResult: true),
        new("event-change", NotificationCategory.Event, "日時・会場の変更"),
        new("event-published", NotificationCategory.Event, "イベントの公開"),
        new("registration-open", NotificationCategory.Event, "募集の開始"),
        new("phase-change", NotificationCategory.Event, "フェーズの変更"),
        new("registration-closed", NotificationCategory.Event, "募集の終了"),
        new("passkey-added", NotificationCategory.Account, "パスキーの追加の完了", MailForced: true), // アカウント保護：メールは認証サービスが送る（強制）。受信箱・Pushは本人の設定
        new("passkey-deleted", NotificationCategory.Account, "パスキーの削除の完了", MailForced: true),
        new("email-changed", NotificationCategory.Account, "メールアドレスの変更の完了", MailForced: true),
        new("daily-digest", NotificationCategory.Admin, "日次ダイジェスト（管理者向け）", AllowNone: true), // QNT41＝A。全体管理者・担当管理者だけ。既定はメールだけ（従来の受け取りのまま）
        new("checkin", NotificationCategory.Event, "チェックイン（受付の完了）"), // QNT39：チェックインされた本人へ。プッシュ初期オン・メール初期オフ（強制でない通知の既定）
    ];

    public static NotificationKindInfo? Find(string id) => All.FirstOrDefault(k => string.Equals(k.Id, id, StringComparison.Ordinal));

    /// <summary>
    /// 既定（行なし）：本人の操作の結果は使える手段をすべてオン、ほかはプッシュが使えればプッシュだけ、使えなければメールだけ（QNT13）。
    /// プッシュのみの種類はメールを出さない（QNT6）。
    /// </summary>
    public static NotificationKindSavedSetting Default(NotificationKindInfo k, bool pushUsable)
    {
        if (k.AllowNone) return new(true, false, null);
        if (k.PushOnly) return new(false, true, k.DefaultLeadMinutes);
        if (k.OwnActionResult) return new(true, pushUsable, k.DefaultLeadMinutes);
        return new(!pushUsable, pushUsable, k.DefaultLeadMinutes);
    }

    /// <summary>
    /// 実効値。保存済みの設定（なければ既定）に、次を重ねる。保存した設定そのものは変えない（プッシュが戻れば設定どおりに戻る）。
    /// ・プッシュのみ：メールは常にオフ（QNT6）。プッシュは本人がオフにできる（QNT11）。プッシュが使えなければ届かない（設定は保持。QNT3）。
    /// ・メール強制：メールは常にオン。
    /// ・それ以外：プッシュが使えない間はメールを必須にする（QNT12）。使える間は、どちらか1つ以上が必要で、両方オフなら既定の手段に補う（QNT2）。
    /// </summary>
    public static NotificationKindEffective Resolve(NotificationKindInfo k, NotificationKindSavedSetting? saved, bool pushUsable)
    {
        var s = saved ?? Default(k, pushUsable);
        var lead = s.LeadMinutes is >= MinLeadMinutes and <= MaxLeadMinutes ? s.LeadMinutes : k.DefaultLeadMinutes;
        if (k.DefaultLeadMinutes is null) lead = null;
        if (k.AllowNone) return new(k.Id, s.Mail, s.Push && pushUsable, true, pushUsable, null, pushUsable || !s.Push ? null : "プッシュ通知が使えないため、プッシュは届きません。");
        if (k.PushOnly)
            return new(k.Id, false, s.Push && pushUsable, false, true, lead, pushUsable ? null : "プッシュ通知が使えないため、この通知は届きません。");
        if (k.MailForced)
            return new(k.Id, true, s.Push && pushUsable, false, pushUsable, lead, null);
        if (!pushUsable)
            return new(k.Id, true, false, false, false, lead, PushUnavailableNotice);
        var mail = s.Mail; var push = s.Push;
        if (!mail && !push) { var d = Default(k, pushUsable); mail = d.Mail; push = d.Push; }
        return new(k.Id, mail, push, true, true, lead, null);
    }

    /// <summary>保存してよい設定か（QNT2：強制でない通知は、どちらか1つ以上が必要。プッシュのみの種類はメールを保存しない。「何分前」は範囲内）。</summary>
    public static bool IsValidToSave(NotificationKindInfo k, NotificationKindSavedSetting s)
    {
        if (s.LeadMinutes is { } m && (k.DefaultLeadMinutes is null || m < MinLeadMinutes || m > MaxLeadMinutes)) return false;
        if (k.AllowNone) return true;
        if (k.PushOnly) return !s.Mail;
        if (k.MailForced) return s.Mail;
        return s.Mail || s.Push;
    }
}
