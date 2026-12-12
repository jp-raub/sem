#!/usr/bin/env python3
"""現在の公開イベントが正式候補に一致する場合だけ通知を許可する。"""
import json
import os
from pathlib import Path

from observe import DeferredObservation, ObservationError, eligible
from updater import CDException, GitHub


def main():
    try:
        if (os.environ.get('GITHUB_REPOSITORY') != 'jp-raub/sem'
                or os.environ.get('GITHUB_EVENT_NAME') != 'workflow_run'
                or not os.environ.get('GH_TOKEN')):
            raise ObservationError('INVALID_CONTEXT')
        event = json.loads(Path(os.environ['GITHUB_EVENT_PATH']).read_text())
        try:
            eligible(GitHub(os.environ['GH_TOKEN']), event)
            decision = 'notify'
        except DeferredObservation:
            # 候補がまだ無いだけ。通知せず、次の公開周期が観測する（失敗にしない）。
            decision = 'deferred'
        except ObservationError as error:
            if str(error) != 'TRIGGER_NOT_CURRENT_CANDIDATE':
                raise
            # Valid but different publication identity: never send a wake. The
            # independent observer will verify the current candidate and runtime.
            decision = 'not_current'
        with open(os.environ['GITHUB_OUTPUT'], 'a', encoding='utf-8') as out:
            out.write('decision=' + decision + '\n')
        print({'notify': '正式な配布候補を確認しました。通知へ進みます。',
               'deferred': '現在のmainの配布候補はまだ観測できないため通知しません。次の公開周期が観測します。',
               }.get(decision, '起動元は現在の配布候補ではないため通知を省略します。最新候補の反映を確認します。'))
        return 0
    except (ObservationError, CDException, KeyError, TypeError, ValueError, OSError):
        # 失敗時に入力・URL・トークンや例外メッセージを出力しない。
        print('配布候補の確認ができないため通知しません。timerは維持します。')
        return 1


if __name__ == '__main__':
    raise SystemExit(main())
