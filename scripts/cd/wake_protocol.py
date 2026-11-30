"""Authenticated, bounded wake-up messages; never a deployment authorization."""
import hashlib
import hmac
import json
import re
import secrets
import time

MAX_AGE = 120
MAX_BODY = 256
KEY = re.compile(r'[0-9a-f]{64}')
NONCE = re.compile(r'[0-9a-f]{32}')
MAC = re.compile(r'[0-9a-f]{64}')


def key_bytes(key):
    if not isinstance(key, str) or not KEY.fullmatch(key):
        raise ValueError('invalid wake key')
    return bytes.fromhex(key)


def make_message(key, now=None):
    timestamp = int(time.time() if now is None else now)
    nonce = secrets.token_hex(16)
    body = json.dumps({'timestamp': timestamp, 'nonce': nonce}, separators=(',', ':')).encode('ascii')
    signature = hmac.new(key_bytes(key), body, hashlib.sha256).hexdigest()
    return body, signature


def verify(key, body, signature, now=None):
    if len(body) > MAX_BODY or not isinstance(signature, str) or not MAC.fullmatch(signature):
        raise ValueError('invalid message')
    expected = hmac.new(key_bytes(key), body, hashlib.sha256).hexdigest()
    if not hmac.compare_digest(signature, expected):
        raise ValueError('invalid message')
    try:
        def unique(pairs):
            result = {}
            for k, v in pairs:
                if k in result:
                    raise ValueError('duplicate key')
                result[k] = v
            return result
        data = json.loads(body, object_pairs_hook=unique)
        if type(data) is not dict or set(data) != {'timestamp', 'nonce'}:
            raise ValueError('invalid message')
        if type(data['timestamp']) is not int or not isinstance(data['nonce'], str) or not NONCE.fullmatch(data['nonce']):
            raise ValueError('invalid message')
        clock = int(time.time() if now is None else now)
        if abs(clock - data['timestamp']) > MAX_AGE:
            raise ValueError('expired message')
        return data['nonce']
    except (UnicodeError, ValueError, TypeError):
        raise ValueError('invalid message') from None
