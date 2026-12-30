using Sem.Web.Runtime;
// 通知の種類ごとの設定の規則（NotificationKindRules。決定QNT2・3・6・11・12・13・15）。純粋な規則なのでDB・送信器は使わない。
static class KindRulesChecks
{
    static int n;
    static void Check(bool ok, string name) { n++; if (!ok) throw new Exception("KindRulesChecks: " + name); }
    public static Task RunAsync()
    {
        var open = NotificationKindRules.Find("opening")!; var start = NotificationKindRules.Find("part-start")!; var prog = NotificationKindRules.Find("progress-start")!;
        var other = new NotificationKindInfo("x", NotificationCategory.Account, "テスト");
        var own = new NotificationKindInfo("y", NotificationCategory.Registration, "本人の操作", OwnActionResult: true);
        var forced = new NotificationKindInfo("z", NotificationCategory.Account, "強制", MailForced: true);
        // 既定
        Check(NotificationKindRules.Default(start, true) == new NotificationKindSavedSetting(false, true, 5) && NotificationKindRules.Default(prog, true).LeadMinutes == 5, "曲開始・進行開始の既定は5分前でプッシュのみ（QNT15）");
        Check(NotificationKindRules.Default(open, false).LeadMinutes == 120 && NotificationKindRules.Find("preparation")!.DefaultLeadMinutes == 10, "開催は120分・準備は10分のまま");
        Check(NotificationKindRules.Default(other, true) == new NotificationKindSavedSetting(false, true, null) && NotificationKindRules.Default(other, false) == new NotificationKindSavedSetting(true, false, null), "その他の既定は、プッシュが使えればプッシュのみ、使えなければメールのみ（QNT13）");
        Check(NotificationKindRules.Default(own, true) == new NotificationKindSavedSetting(true, true, null) && NotificationKindRules.Default(own, false) == new NotificationKindSavedSetting(true, false, null), "本人の操作の結果は使える手段をすべてオン（QNT13）");
        // 実効値
        var e = NotificationKindRules.Resolve(start, null, true);
        Check(!e.Mail && e.Push && !e.MailCanChange && e.PushCanChange && e.LeadMinutes == 5, "プッシュのみの種類はメールを出さず、プッシュは切り替えられる（QNT6・11）");
        e = NotificationKindRules.Resolve(start, new(false, false, null), true);
        Check(!e.Mail && !e.Push, "プッシュのみの種類は本人がオフにできる（QNT11）");
        e = NotificationKindRules.Resolve(start, new(false, true, 9), false);
        Check(!e.Mail && !e.Push && e.Notice is not null && e.LeadMinutes == 9, "プッシュが使えないと届かないと示す。設定は保持（QNT3）");
        e = NotificationKindRules.Resolve(other, new(false, true, null), false);
        Check(e.Mail && !e.Push && !e.MailCanChange && e.Notice == NotificationKindRules.PushUnavailableNotice, "プッシュが使えない間はメール必須（QNT12）");
        e = NotificationKindRules.Resolve(other, new(false, true, null), true);
        Check(!e.Mail && e.Push && e.MailCanChange && e.PushCanChange && e.Notice is null, "プッシュが戻れば保存した設定どおりに戻る");
        e = NotificationKindRules.Resolve(other, new(true, false, null), true);
        Check(e.Mail && !e.Push, "保存どおり（メールのみ）。本人がオフにしたプッシュは戻らない");
        e = NotificationKindRules.Resolve(other, new(false, false, null), true);
        Check(e.Mail != e.Push, "両方オフの保存値は既定の手段へ補う（QNT2）");
        e = NotificationKindRules.Resolve(forced, new(false, false, null), true);
        Check(e.Mail && !e.Push && !e.MailCanChange, "メール強制はメールを外せない");
        e = NotificationKindRules.Resolve(other, null, true);
        Check(e.LeadMinutes is null, "「何分前」がない種類は null");
        e = NotificationKindRules.Resolve(open, new(false, true, 5000), true);
        Check(e.LeadMinutes == 120, "範囲外の「何分前」は既定にする");
        // 保存の検査
        Check(NotificationKindRules.IsValidToSave(other, new(true, false, null)) && NotificationKindRules.IsValidToSave(other, new(false, true, null)) && !NotificationKindRules.IsValidToSave(other, new(false, false, null)), "強制でない通知はどちらか1つ以上が必要（QNT2）");
        Check(NotificationKindRules.IsValidToSave(start, new(false, false, 5)) && !NotificationKindRules.IsValidToSave(start, new(true, true, null)), "プッシュのみの種類は、プッシュをオフにでき、メールは保存できない");
        Check(!NotificationKindRules.IsValidToSave(forced, new(false, true, null)) && NotificationKindRules.IsValidToSave(forced, new(true, false, null)), "メール強制はメールが必要");
        Check(!NotificationKindRules.IsValidToSave(start, new(false, true, 0)) && !NotificationKindRules.IsValidToSave(start, new(false, true, 1441)) && NotificationKindRules.IsValidToSave(start, new(false, true, 1)) && NotificationKindRules.IsValidToSave(start, new(false, true, 1440)) && !NotificationKindRules.IsValidToSave(other, new(true, true, 5)), "「何分前」は1〜1440で、ある種類だけ");
        Check(NotificationKindRules.All.Select(k => k.Id).Distinct().Count() == NotificationKindRules.All.Count && NotificationKindRules.Find("nope") is null, "種類のIDは重複せず、未知の種類は見つからない");
        Console.Error.WriteLine($"KindRulesChecks: {n}件");
        return Task.CompletedTask;
    }
}
