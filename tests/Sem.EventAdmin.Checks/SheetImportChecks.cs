using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Sem.Web.Runtime;
using Sem.Web.Runtime.PushDelivery;
using static Checks;

/// <summary>公開Spreadsheet URL取込（T42）の検査。URL検査・取得先の組立・接続先アドレス規則・応答の扱い（偽ハンドラー）・APIの順序（偽の取得口）。実際のGoogleへは接続しない（未確認）。</summary>
static class SheetImportChecks
{
    const string Id = "1AbCdEfGhIjKlMnOpQrStUvWxYz0123456789";
    const string Header = "Kind,Title,Artist,Duration,Prep,Parts\n";

    sealed class FakeFetcher(Func<SheetFetchResult> next) : IPublicSheetFetcher
    {
        public int Calls; public string? LastId, LastGid;
        public Task<SheetFetchResult> FetchAsync(string id, string? gid, CancellationToken ct) { Calls++; LastId = id; LastGid = gid; return Task.FromResult(next()); }
    }

    sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public Uri? Last;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { Last = request.RequestUri; return Task.FromResult(respond(request)); }
    }

    static HttpResponseMessage Csv(byte[] body, string type = "text/csv", int status = 200)
    {
        var r = new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent(body) };
        r.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type.Split(';')[0]) { CharSet = "utf-8" };
        return r;
    }

    static async Task<SheetFetchResult> Fetch(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        using var f = new HttpPublicSheetFetcher(new StubHandler(respond), TimeSpan.FromSeconds(5));
        return await f.FetchAsync(Id, null, CancellationToken.None);
    }

    public static async Task RunUnitAsync()
    {
        string u(string tail) => $"https://docs.google.com/spreadsheets/d/{Id}{tail}";
        Check(PublicSheetUrl.TryParse(u("/edit"), out var id, out var gid) && id == Id && gid is null, "共有リンクの形を受ける");
        Check(PublicSheetUrl.TryParse(u("/edit#gid=123"), out _, out gid) && gid == "123", "gid（#）を読む");
        Check(PublicSheetUrl.TryParse(u("/edit?usp=sharing&gid=45"), out _, out gid) && gid == "45", "gid（?）を読む");
        Check(PublicSheetUrl.TryParse(u(""), out _, out _), "末尾なしも受ける");
        foreach (var bad in new[]
        {
            "", " " + u("/edit"), u("/edit") + " ", "http://docs.google.com/spreadsheets/d/" + Id, $"https://docs.google.com:8443/spreadsheets/d/{Id}", $"https://user@docs.google.com/spreadsheets/d/{Id}",
            $"https://docs.google.com.evil.example/spreadsheets/d/{Id}", $"https://evil.example/spreadsheets/d/{Id}", $"https://drive.google.com/spreadsheets/d/{Id}", $"https://127.0.0.1/spreadsheets/d/{Id}",
            $"https://docs.google.com/document/d/{Id}/edit", "https://docs.google.com/spreadsheets/d/short/edit", u("/edit#gid=abc"), u("/edit#gid=1&gid=2"), u("/edit#gid=1234567890123"),
            $"https://docs.google.com/spreadsheets/d/{Id}/../../x", "file:///etc/passwd", "ftp://docs.google.com/spreadsheets/d/" + Id, "//docs.google.com/spreadsheets/d/" + Id, u("/edit\n"), new string('a', 2001)
        })
            Check(!PublicSheetUrl.TryParse(bad, out _, out _), "拒否する入力：" + (bad.Length > 40 ? bad[..40] : bad).Replace("\n", "\\n"));
        Check(HttpPublicSheetFetcher.BuildUri(Id, "7").ToString() == $"https://docs.google.com/spreadsheets/d/{Id}/export?format=csv&gid=7" && HttpPublicSheetFetcher.BuildUri(Id, null).Host == "docs.google.com", "取得先はIDとgidだけから組み立てる");

        var policy = ProductionPushEndpointPolicy.Instance;
        Check(new[] { "127.0.0.1", "10.0.0.1", "192.168.1.1", "172.16.0.1", "169.254.169.254", "::1", "fe80::1", "fc00::1", "::ffff:10.0.0.1", "100.64.0.1", "0.0.0.0" }.All(a => !policy.AllowsAddress(IPAddress.Parse(a))), "内部・予約アドレスへは接続しない");
        Check(policy.AllowsAddress(IPAddress.Parse("142.250.196.110")) && policy.AllowsAddress(IPAddress.Parse("2607:f8b0:4004:c1b::64")), "公開アドレスは許す");

        var ok = await Fetch(_ => Csv(Encoding.UTF8.GetBytes(Header + "Song,a,,1:00,,Vo\n")));
        Check(ok.Csv is not null && ok.Csv.StartsWith("Kind,") && ok.Reason is null, "200・text/csv・UTF-8は成功");
        Check((await Fetch(_ => new HttpResponseMessage(HttpStatusCode.Found))).Reason == SheetFetchResult.NotPublic, "Locationのない3xxは公開されていない");
        HttpResponseMessage Redirect(string to) { var r = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect); r.Headers.Location = new Uri(to); return r; }
        Check((await Fetch(q => q.RequestUri!.Host == "docs.google.com" ? Redirect("https://doc-0g-ag-sheets.googleusercontent.com/export/abc?x=1") : Csv(Encoding.UTF8.GetBytes(Header)))).Csv is not null, "googleusercontent.comへのリダイレクトは追って取得する");
        foreach (var to in new[] { "https://accounts.google.com/ServiceLogin?x=1", "http://doc-1.googleusercontent.com/x", "https://evil.example/x", "https://googleusercontent.com.evil.example/x", "https://127.0.0.1/x", "https://doc-1.googleusercontent.com:8443/x", "https://user@doc-1.googleusercontent.com/x", "https://[::1]/x", "https://evilgoogleusercontent.com/x" })
        {
            var seen = new List<string>();
            var rr = await Fetch(q => { seen.Add(q.RequestUri!.Host); return q.RequestUri!.Host == "docs.google.com" ? Redirect(to) : Csv(Encoding.UTF8.GetBytes(Header)); });
            Check(rr.Reason == SheetFetchResult.NotPublic && seen.Count == 1, "許可外のリダイレクト先へは接続せず公開されていない扱い：" + to);
        }
        var loops = 0;
        Check((await Fetch(q => { loops++; return Redirect("https://docs.google.com/spreadsheets/d/x/export"); })).Reason == SheetFetchResult.NotPublic && loops == HttpPublicSheetFetcher.RedirectsMax + 1, "リダイレクトは最大3回まで");
        Check((await Fetch(_ => new HttpResponseMessage(HttpStatusCode.Forbidden))).Reason == SheetFetchResult.NotPublic && (await Fetch(_ => new HttpResponseMessage(HttpStatusCode.NotFound))).Reason == SheetFetchResult.NotPublic, "401／403／404は公開されていない");
        Check((await Fetch(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError))).Reason == SheetFetchResult.Unreachable, "5xxは接続不可");
        Check((await Fetch(_ => Csv([1, 2], "text/html"))).Reason == SheetFetchResult.NotCsv, "text/html（ログインページ等）はCSVではない");
        Check((await Fetch(_ => Csv([0xFF, 0xFE, 0x41]))).Reason == SheetFetchResult.NotCsv, "UTF-8でない本文は拒否");
        Check((await Fetch(_ => Csv(new byte[EventTimetableImportRules.CsvBytesMax + 1]))).Reason == SheetFetchResult.TooLarge, "1MiB超は拒否");
        Check((await Fetch(_ => Csv(new byte[EventTimetableImportRules.CsvBytesMax]))).Reason is null, "ちょうど1MiBは受ける");
        var handler = new StubHandler(_ => throw new HttpRequestException("x"));
        using (var f = new HttpPublicSheetFetcher(handler, TimeSpan.FromSeconds(5)))
            Check((await f.FetchAsync(Id, "9", CancellationToken.None)).Reason == SheetFetchResult.Unreachable && handler.Last!.Host == "docs.google.com" && handler.Last.Query.Contains("gid=9") && handler.Last.AbsolutePath.EndsWith("/export"), "通信失敗は接続不可（値は出さない）");
    }

    static string Path(string id) => $"/api/ui/events/{id}/timetable/import/sheet-preview";
    static string OptionsPath(string id) => $"/api/ui/events/{id}/timetable/import/options";
    static string Code(Resp r) => r.Json().TryGetProperty("code", out var c) ? c.GetString()! : "";

    public static async Task RunApiAsync()
    {
        var fetcher = new FakeFetcher(() => SheetFetchResult.Ok(Header + "Song,新曲,歌手,3:00,,Vo\nTransition,転換,,0:30,,\n"));
        await using var h = await Harness.StartAsync(o => { o.SheetImportEnabled = true; o.SheetImportUserPermitLimit = 100000; }, services: s => s.AddSingleton<IPublicSheetFetcher>(fetcher));
        var manager = await h.SeedUser("sh-manager"); var other = await h.SeedUser("sh-other"); var general = await h.SeedUser("sh-general");
        await ImportChecks.Seed(h, "sh-e1", null, manager); await ImportChecks.Seed(h, "sh-e2", null, other);
        var (m, _) = await h.Login(manager); var (o, _) = await h.Login(other); var (g, _) = await h.Login(general);
        var url = $"https://docs.google.com/spreadsheets/d/{Id}/edit#gid=5";
        var before = ImportChecks.DbHash(h);
        var r = await m.Post(Path("sh-e1"), new { url });
        Check(r.Code == 200 && r.Json().GetProperty("applicable").GetBoolean() && r.Json().GetProperty("summary").GetProperty("add").GetInt32() == 2 && fetcher.LastId == Id && fetcher.LastGid == "5", "担当管理者はURLからプレビューを得る（CSVと同じ形）");
        Check(ImportChecks.DbHash(h) == before, "URL取込のプレビューはDBを変えない");
        var opt = await m.Get(OptionsPath("sh-e1"));
        Check(opt.Code == 200 && opt.Json().GetProperty("sheetImportEnabled").GetBoolean() && opt.Json().EnumerateObject().Count() == 1 && ImportChecks.DbHash(h) == before, "取込の設定の読取：有効なら true だけを返す（QRQ17。DBは変えない）");
        Check((await h.NewClient().Get(OptionsPath("sh-e1"))).Code == 401 && (await o.Get(OptionsPath("sh-e1"))).Code == 404 && (await g.Get(OptionsPath("sh-e1"))).Code == 404 && (await m.Get(OptionsPath("nope"))).Code == 404 && (await m.Get(OptionsPath("sh-e1") + "?x=1")).Code == 400, "取込の設定の読取：未ログイン401・非担当／一般／不明は404・クエリは400");
        fetcher.Calls = 0;
        Check((await h.NewClient().Post(Path("sh-e1"), new { url })).Code == 401, "未ログインは401");
        Check((await o.Post(Path("sh-e1"), new { url })).Code == 404 && (await g.Post(Path("sh-e1"), new { url })).Code == 404 && (await m.Post(Path("nope"), new { url })).Code == 404, "非担当・一般・不明は同じ404");
        Check(fetcher.Calls == 0, "権限がなければ取得しない");
        foreach (var bad in new object[] { new { url = "https://evil.example/x" }, new { url = "http://127.0.0.1/" }, new { url = 3 }, new { url, extra = 1 }, new { } })
        {
            var b = await m.Post(Path("sh-e1"), bad);
            Check(b.Code == 400 && fetcher.Calls == 0, "不正なURL・本文は400で取得しない");
        }
        Check(Code(await m.Post(Path("sh-e1"), new { url = "https://evil.example/x" })) == "url" && Code(await m.Post(Path("sh-e1"), new { url = 3 })) == "body", "400のコード（url／body）");
        var fail = new FakeFetcher(() => SheetFetchResult.Fail(SheetFetchResult.NotPublic));
        await using (var h2 = await Harness.StartAsync(o => { o.SheetImportEnabled = true; o.SheetImportUserPermitLimit = 100000; }, services: s => s.AddSingleton<IPublicSheetFetcher>(fail)))
        {
            var mgr = await h2.SeedUser("sh2-manager"); await ImportChecks.Seed(h2, "sh-e1", null, mgr); var (c, _) = await h2.Login(mgr);
            var f = await c.Post(Path("sh-e1"), new { url });
            Check(f.Code == 502 && Code(f) == "sheetFetch" && f.Json().GetProperty("reason").GetString() == "notPublic" && !f.Json().ToString().Contains(Id), "取得失敗は502 sheetFetch（IDを返さない）");
        }
        var bomb = new FakeFetcher(() => SheetFetchResult.Ok("Kind,Title\u0000,Duration\n"));
        await using (var h3 = await Harness.StartAsync(o => { o.SheetImportEnabled = true; o.SheetImportUserPermitLimit = 100000; }, services: s => s.AddSingleton<IPublicSheetFetcher>(bomb)))
        {
            var mgr = await h3.SeedUser("sh3-manager"); await ImportChecks.Seed(h3, "sh-e1", null, mgr); var (c, _) = await h3.Login(mgr);
            Check(Code(await c.Post(Path("sh-e1"), new { url })) == "encoding", "取得した内容にもCSVと同じ文字検査（encoding）");
        }
        var never = new FakeFetcher(() => SheetFetchResult.Ok(Header));
        await using (var h4 = await Harness.StartAsync(services: s => s.AddSingleton<IPublicSheetFetcher>(never)))
        {
            var mgr = await h4.SeedUser("sh4-manager"); await ImportChecks.Seed(h4, "sh-e1", null, mgr); var (c, _) = await h4.Login(mgr);
            var d = await c.Post(Path("sh-e1"), new { url });
            Check(d.Code == 409 && Code(d) == "sheetUnavailable" && never.Calls == 0, "既定（無効）では409 sheetUnavailable・取得しない");
            Check(!new EventAdminOptions().SheetImportEnabled && new EventAdminOptions().SheetImportUserPermitLimit == 6, "既定は無効・ユーザー別6回");
            var dopt = await c.Get(OptionsPath("sh-e1"));
            Check(dopt.Code == 200 && !dopt.Json().GetProperty("sheetImportEnabled").GetBoolean() && never.Calls == 0, "既定（無効）の取込の設定の読取は false（取得しない。QRQ17）");
        }
        var blocked = new FakeFetcher(() => SheetFetchResult.Ok(Header));
        await using (var h5 = await Harness.StartAsync(o => { o.SheetImportEnabled = true; o.SheetImportUserPermitLimit = 100000; }, services: s => s.AddSingleton<IPublicSheetFetcher>(blocked)))
        {
            var mgr = await h5.SeedUser("sh5-manager"); await ImportChecks.Seed(h5, "sh-e1", e => { e.PhaseKind = "View"; e.ManualPhaseOverride = true; foreach (var p in e.Phases) p.IsActive = p.Kind == "View"; }, mgr);
            var (c, _) = await h5.Login(mgr);
            var x = await c.Post(Path("sh-e1"), new { url });
            Check(x.Code == 409 && Code(x) == "importNotAllowed" && blocked.Calls == 0, "取込資格がなければ取得しない（外向き通信の前に409）");
        }
        await using (var h6 = await Harness.StartAsync(o => { o.SheetImportEnabled = true; o.SheetImportUserPermitLimit = 2; }, services: s => s.AddSingleton<IPublicSheetFetcher>(new FakeFetcher(() => SheetFetchResult.Ok(Header + "Song,a,,1:00,,Vo\n")))))
        {
            var mgr = await h6.SeedUser("sh6-manager"); await ImportChecks.Seed(h6, "sh-e1", null, mgr); var (c, _) = await h6.Login(mgr);
            var codes = new List<int>(); for (var i = 0; i < 4; i++) codes.Add((await c.Post(Path("sh-e1"), new { url })).Code);
            Check(codes.Take(2).All(x => x == 200) && codes.Skip(2).All(x => x == 429), "URL取込は別枠の流量制限（3回目から429）");
        }
    }
}
