using System.Net;
using System.Net.Sockets;
using System.Text;

// loopbackだけで待ち受ける検査用の最小SMTPサーバー（tests/Sem.MailSettings.Checks の写し。元は Sem.Mail.Checks。途中停止のため破棄を冪等にした）。外部へ接続せず、受け取った内容を検査へ返す。
sealed class FakeSmtpServer : IAsyncDisposable
{
    readonly TcpListener listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource stop = new();
    readonly Task loop;
    readonly string mode;
    public int Connections;
    public readonly List<string> Messages = new();
    public Action<string>? Received; // 受信した本文（250 を返す前。合成ホストがファイルへ書く）
    public string? AuthUser, AuthPassword;
    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    // mode: accept／rcpt550／rcpt451／authfail／drop／silent
    public FakeSmtpServer(string mode)
    {
        this.mode = mode;
        listener.Start();
        loop = Task.Run(Accept);
    }

    async Task Accept()
    {
        try {
            while (!stop.IsCancellationRequested) {
                var client = await listener.AcceptTcpClientAsync(stop.Token);
                Interlocked.Increment(ref Connections);
                _ = Task.Run(() => Serve(client));
            }
        } catch (OperationCanceledException) { } catch (ObjectDisposedException) { } catch (SocketException) { }
    }

    async Task Serve(TcpClient client)
    {
        using var _ = client;
        try {
            if (mode == "drop") return;
            if (mode == "silent") { await Task.Delay(Timeout.Infinite, stop.Token); return; }
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 fake.invalid ESMTP");
            while (await reader.ReadLineAsync(stop.Token) is { } line) {
                var verb = line.Split(' ', 2)[0].ToUpperInvariant();
                if (verb is "EHLO" or "HELO") { await writer.WriteAsync("250-fake.invalid\r\n250-AUTH PLAIN\r\n250 8BITMIME\r\n"); continue; }
                if (verb == "AUTH") {
                    var arg = line.Split(' ', 3).ElementAtOrDefault(2);
                    if (arg is null) { await writer.WriteLineAsync("334 "); arg = await reader.ReadLineAsync(stop.Token); }
                    var parts = Encoding.UTF8.GetString(Convert.FromBase64String(arg ?? "")).Split('\0');
                    if (mode == "authfail") { await writer.WriteLineAsync("535 5.7.8 rejected"); continue; }
                    AuthUser = parts.ElementAtOrDefault(1); AuthPassword = parts.ElementAtOrDefault(2);
                    await writer.WriteLineAsync("235 ok"); continue;
                }
                if (verb == "RCPT") { await writer.WriteLineAsync(mode == "rcpt550" ? "550 no such user" : mode == "rcpt451" ? "451 try later" : "250 ok"); continue; }
                if (verb == "DATA") {
                    await writer.WriteLineAsync("354 go");
                    var body = new StringBuilder();
                    while (await reader.ReadLineAsync(stop.Token) is { } data && data != ".") body.Append(data).Append('\n');
                    lock (Messages) Messages.Add(body.ToString());
                    Received?.Invoke(body.ToString());
                    await writer.WriteLineAsync("250 queued"); continue;
                }
                if (verb == "QUIT") { await writer.WriteLineAsync("221 bye"); return; }
                await writer.WriteLineAsync("250 ok");
            }
        } catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or FormatException) { }
    }

    int disposed;
    // 巻き戻し演習で途中停止するため、2回目の破棄は何もしない。
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1) return;
        stop.Cancel();
        listener.Stop();
        try { await loop; } catch (Exception) { }
        stop.Dispose();
    }
}
