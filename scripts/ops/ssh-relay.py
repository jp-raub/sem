#!/usr/bin/env python3
"""手元のPCの localhost:<手元ポート> へ来た接続を、ssh の標準入出力経由で、SSH先の 127.0.0.1:<先ポート> へ中継する（V8の初回設定の試行用）。
SSH先の sshd が AllowTcpForwarding no でも使える（ポート転送ではなく、SSH先で bash の /dev/tcp を開くだけ）。SSH先の設定は変えず、LANへも公開しない。
使い方: python3 ssh-relay.py <SSH接続先> [先ポート=18443] [手元ポート=先ポートと同じ]
  curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/ssh-relay.py | python3 - <SSH接続先>
  Windows のコマンドプロンプトでは python3 の代わりに python（または py）。Mac・Windows とも Python 3.8 以上と ssh（OpenSSH）が要る。
手元は 127.0.0.1 だけで待ち受ける。止めるときは Ctrl+C。接続のたびに ssh を1本起動するので、鍵（またはエージェント）でパスワードなしに入れること。
"""
import os, shlex, socket, subprocess, sys, threading

def main():
    a = sys.argv[1:]
    if not a or a[0] in ('-h', '--help'):
        print(__doc__); return 2
    host = a[0]
    rport = int(a[1]) if len(a) > 1 else 18443
    lport = int(a[2]) if len(a) > 2 else rport
    ssh = shlex.split(os.environ.get('SSH_COMMAND', 'ssh'))
    remote = ("bash -c 'exec 3<>/dev/tcp/127.0.0.1/%d; cat <&3 & b=$!; cat >&3; sleep 1; kill $b 2>/dev/null'" % rport)
    srv = socket.socket(); srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    try:
        srv.bind(('127.0.0.1', lport))
    except OSError as e:
        print('手元のポート %d を使えません（%s）。別のポートを3つ目の引数で指定してください。' % (lport, e), file=sys.stderr); return 1
    srv.listen(16)
    print('中継中: https://localhost:%d  →  %s の 127.0.0.1:%d （止めるには Ctrl+C）' % (lport, host, rport))

    def serve(c):
        p = subprocess.Popen(ssh + ['-T', '-o', 'LogLevel=ERROR', '-o', 'BatchMode=yes', host, remote],
                             stdin=subprocess.PIPE, stdout=subprocess.PIPE)
        def up():
            try:
                while True:
                    d = c.recv(65536)
                    if not d: break
                    p.stdin.write(d); p.stdin.flush()
            except OSError: pass
            try: p.stdin.close()
            except OSError: pass
        threading.Thread(target=up, daemon=True).start()
        try:
            while True:
                d = p.stdout.read1(65536) if hasattr(p.stdout, 'read1') else p.stdout.read(1)
                if not d: break
                c.sendall(d)
        except OSError: pass
        finally:
            try: c.close()
            except OSError: pass
            try: p.kill()
            except OSError: pass
    try:
        while True:
            c, _ = srv.accept()
            threading.Thread(target=serve, args=(c,), daemon=True).start()
    except KeyboardInterrupt:
        print('\n止めました。')
    return 0

sys.exit(main())
