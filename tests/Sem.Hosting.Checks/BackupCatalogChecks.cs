using Sem.Hosting;

// バックアップ一覧（全保管の統合）と削除（BackupCatalog）の検査。合成の一時ディレクトリだけ。
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
static partial class BackupRunnerChecks
{
    static string CatMake(Layout l, string name, bool verified = true, long bytes = 10)
    {
        var dir = Path.Combine(l.Bk, name); Directory.CreateDirectory(dir, Dir700); File.WriteAllText(Path.Combine(dir, "data.bin"), "x");
        if (verified) File.WriteAllText(Path.Combine(dir, "verified.json"), "{\"files\":[],\"bytes\":" + bytes + "}");
        return name[^32..];
    }

    static async Task BackupCatalogAsync()
    {
        var l = await NewAsync("catalog");
        var t = SsNow;
        var idAuto = CatMake(l, BackupNames.Create(BackupKind.Auto, t.AddHours(-1)), bytes: 100);
        var idManual = CatMake(l, BackupNames.Create(BackupKind.Manual, t.AddHours(-2)), bytes: 200);
        var idPre = CatMake(l, BackupNames.CreatePreRestore(t.AddHours(-3)));
        var idMig = CatMake(l, BackupNames.CreatePreMigrate(t.AddHours(-4)));
        var idSet = CatMake(l, BackupNames.CreateServiceSettings(t.AddHours(-5)), bytes: 5);
        var idBroken = CatMake(l, BackupNames.Create(BackupKind.Manual, t.AddHours(-6)), verified: false);
        var evName = "event-manual-20261220T000000000-" + new string('e', 32); CatMake(l, evName);
        Directory.CreateDirectory(Path.Combine(l.Bk, "unrelated")); File.WriteAllText(Path.Combine(l.Bk, "note.txt"), "x");
        var view = BackupCatalog.List(l.Bk);
        Check(view is not null && !view.Truncated && view.Items.Count == 6, "一覧：保管6件（イベント単位・形式外は含めない）");
        Check(view!.Items.Select(i => i.Reason).SequenceEqual(["auto", "manual", "pre-restore", "pre-migrate", "settings", "manual"]), "一覧：新しい順・取得理由の固定語");
        Check(view.Items[0].Id == idAuto && view.Items[0].Valid && view.Items[0].Bytes == 100 && !view.Items[5].Valid && view.Items[5].Bytes is null && view.Items[5].Id == idBroken, "一覧：識別子・サイズ・作成途中は valid=false");
        Check(view.Items.All(i => i.Id.Length == 32) && !System.Text.Json.JsonSerializer.Serialize(view).Contains("manual-2") && !System.Text.Json.JsonSerializer.Serialize(view).Contains(l.Bk), "一覧：名前・パスを含めない");
        Check(BackupCatalog.List(Path.Combine(l.Bk, "none")) is null, "保存先が無ければ null");

        Check(BackupCatalog.Delete(l.Bk, new string('f', 32)).Stage == "not-found" && BackupCatalog.Delete(l.Bk, "../x").Stage == "not-found" && BackupCatalog.Delete(l.Bk, idAuto.ToUpperInvariant()).Stage == "not-found", "削除：無い・不正・大文字の識別子は not-found");
        Check(BackupCatalog.Delete(l.Bk, "e".PadRight(32, 'e')).Stage == "not-found" && Directory.Exists(Path.Combine(l.Bk, evName)), "削除：イベント単位は消せない");
        var d = BackupCatalog.Delete(l.Bk, idMig);
        Check(d is { Stage: "ok", Reason: "pre-migrate" } && d.At == t.AddHours(-4).ToUnixTimeSeconds() && BackupCatalog.List(l.Bk)!.Items.Count == 5 && !Directory.GetDirectories(l.Bk).Any(x => x.EndsWith(idMig)), "削除：1件だけ消え、種類と取得時刻を返す");
        Check(BackupCatalog.Delete(l.Bk, idBroken).Stage == "ok" && BackupCatalog.Delete(l.Bk, idSet).Reason == "settings", "削除：作成途中・設定の保管も消せる");
        Check(Directory.Exists(Path.Combine(l.Bk, "unrelated")) && File.Exists(Path.Combine(l.Bk, "note.txt")) && BackupCatalog.List(l.Bk)!.Items.Count == 3, "削除：他のものに触れない");
        using (new FileStream(Path.Combine(l.Bk, BackupRunner.LockFileName), new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None }))
            Check(BackupCatalog.Delete(l.Bk, idManual).Stage == "busy" && BackupCatalog.List(l.Bk)!.Items.Count == 3, "削除：保存先が使用中なら busy（消さない）");
        // リンクを含む保管は消さない
        var linkDir = Path.Combine(l.Bk, BackupNames.Create(BackupKind.Manual, t.AddHours(-7))); Directory.CreateDirectory(linkDir, Dir700);
        File.CreateSymbolicLink(Path.Combine(linkDir, "lnk"), "/tmp"); File.WriteAllText(Path.Combine(linkDir, "verified.json"), "{\"files\":[]}");
        Check(BackupCatalog.Delete(l.Bk, linkDir[^32..]).Stage == "failed" && Directory.Exists(linkDir), "削除：リンクを含むものは消さない");
        File.Delete(Path.Combine(linkDir, "lnk")); Directory.Delete(linkDir, true);
    }
}
