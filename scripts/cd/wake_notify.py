#!/usr/bin/env python3
"""Send a single signed wake notification without logging secrets or URLs."""
import os
import sys
import urllib.parse
import urllib.request
from wake_protocol import make_message


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def main():
    url = os.environ.get('SEM_WAKE_URL', '')
    key = os.environ.get('SEM_WAKE_KEY', '')
    if not url and not key:
        print('Wake notification not configured; timer remains the fallback.')
        return 0
    try:
        u = urllib.parse.urlsplit(url)
        if u.scheme != 'https' or not u.hostname or u.username or u.password or u.port not in (None, 443) or u.path != '/wake' or u.query or u.fragment:
            raise ValueError('invalid wake URL')
        body, signature = make_message(key)
        request = urllib.request.Request(url, data=body, method='POST', headers={
            'Content-Type': 'application/json', 'X-SEM-Signature': signature,
            'User-Agent': 'sem-cd-wake/1.0',
        })
        with urllib.request.build_opener(NoRedirect).open(request, timeout=10) as response:
            if response.status != 202:
                raise ValueError('wake rejected')
        print('Wake accepted; deployment must be checked separately.')
        return 0
    except Exception:
        print('Wake not delivered; timer remains the fallback.', file=sys.stderr)
        return 1


if __name__ == '__main__':
    sys.exit(main())
