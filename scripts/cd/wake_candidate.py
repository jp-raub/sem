#!/usr/bin/env python3
"""現在の公開イベントが正式候補に一致する場合だけ通知を許可する。"""
import json
import os
from pathlib import Path

from observe import ObservationError, eligible
from updater import CDException, GitHub


def main():
    try:
        if (os.environ.get('GITHUB_REPOSITORY') != 'jp-raub/sem'
                or os.environ.get('GITHUB_EVENT_NAME') != 'workflow_run'
                or not os.environ.get('GH_TOKEN')):
            raise ObservationError('INVALID_CONTEXT')
        event = json.loads(Path(os.environ['GITHUB_EVENT_PATH']).read_text())
        eligible(GitHub(os.environ['GH_TOKEN']), event)
        print('正式な配布候補を確認しました。通知へ進みます。')
        return 0
    except (ObservationError, CDException, KeyError, TypeError, ValueError, OSError):
        # 失敗時に入力・URL・トークンや例外メッセージを出力しない。
        print('配布候補の確認ができないため通知しません。timerは維持します。')
        return 1


if __name__ == '__main__':
    raise SystemExit(main())
