#!/usr/bin/env python3
"""Unprivileged signed wake listener. systemd path activation runs the updater."""
import argparse
import json
import os
from pathlib import Path
import re
import socket
import time
from http.server import BaseHTTPRequestHandler, HTTPServer
from wake_protocol import MAX_AGE, MAX_BODY, key_bytes, verify


class WakeServer(HTTPServer):
    def __init__(self, address, key, state_dir, trigger_dir):
        super().__init__(address, Handler)
        key_bytes(key)
        self.key = key
        self.state_dir = Path(state_dir)
        self.trigger_dir = Path(trigger_dir)

    def accept_nonce(self, nonce):
        """Persist accepted nonces before wake; corrupt state fails closed."""
        path = self.state_dir / 'seen.json'
        now = int(time.time())
        try:
            entries = json.loads(path.read_text())
            if not isinstance(entries, dict) or len(entries) > 4096:
                raise ValueError('invalid replay state')
            if any(not re.fullmatch('[0-9a-f]{32}', n) or type(t) is not int for n, t in entries.items()):
                raise ValueError('invalid replay state')
        except FileNotFoundError:
            entries = {}
        entries = {n: t for n, t in entries.items() if now - t <= 2 * MAX_AGE}
        if nonce in entries or len(entries) >= 4096:
            return False
        entries[nonce] = now
        temporary = self.state_dir / 'seen.tmp'
        flags = os.O_WRONLY | os.O_CREAT | os.O_TRUNC | os.O_NOFOLLOW
        fd = os.open(temporary, flags, 0o600)
        with os.fdopen(fd, 'w') as f:
            json.dump(entries, f, separators=(',', ':'))
            f.flush()
            os.fsync(f.fileno())
        os.replace(temporary, path)
        dfd = os.open(self.state_dir, os.O_RDONLY | os.O_DIRECTORY)
        try:
            os.fsync(dfd)
        finally:
            os.close(dfd)
        return True

    def trigger(self):
        fd = os.open(self.trigger_dir / 'notify', os.O_WRONLY | os.O_CREAT | os.O_TRUNC | os.O_NOFOLLOW, 0o600)
        try:
            os.write(fd, b'wake\n')
        finally:
            os.close(fd)


class Handler(BaseHTTPRequestHandler):
    server_version = 'sem-cd-wake'
    sys_version = ''

    def setup(self):
        super().setup()
        self.connection.settimeout(5)

    def log_message(self, *args):
        pass  # Never log request headers, signatures or payloads.

    def reply(self, status):
        self.send_response(status)
        self.send_header('Content-Length', '0')
        self.send_header('Cache-Control', 'no-store')
        self.send_header('Connection', 'close')
        self.end_headers()
        self.close_connection = True

    def do_POST(self):
        if self.path != '/wake':
            return self.reply(404)
        lengths = self.headers.get_all('Content-Length', [])
        signatures = self.headers.get_all('X-SEM-Signature', [])
        if len(lengths) != 1 or not re.fullmatch(r'[0-9]{1,3}', lengths[0]) or len(signatures) != 1 or self.headers.get('Transfer-Encoding'):
            return self.reply(400)
        length = int(lengths[0])
        if length < 1 or length > MAX_BODY:
            return self.reply(400)
        try:
            body = self.rfile.read(length)
            if len(body) != length:
                return self.reply(400)
            nonce = verify(self.server.key, body, signatures[0])
            if not self.server.accept_nonce(nonce):
                return self.reply(409)
            self.server.trigger()
        except ValueError:
            return self.reply(403)
        except (OSError, socket.timeout):
            return self.reply(503)
        self.reply(202)  # Accepted only; not a claim that deployment completed.


def main():
    p = argparse.ArgumentParser()
    p.add_argument('--listen', required=True)
    p.add_argument('--port', required=True, type=int)
    p.add_argument('--state-dir', default='/var/lib/sem-cd-wake')
    p.add_argument('--trigger-dir', default='/run/sem-cd-wake')
    args = p.parse_args()
    credentials = Path(os.environ['CREDENTIALS_DIRECTORY'])
    key = (credentials / 'wake-key').read_text(encoding='ascii').strip()
    WakeServer((args.listen, args.port), key, args.state_dir, args.trigger_dir).serve_forever()


if __name__ == '__main__':
    main()
