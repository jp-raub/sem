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
            # この公開は現在の最良の候補ではない（重複した公開・より新しい候補がある）が、反映できる候補は存在する。
            # 通知は「今すぐ確認して」という合図だけで、何を反映するかは更新役が検証して決める。
            # 省略すると、定期の確認を1時間おきにした運用では最大1時間反映が遅れるため、通知する（2026-12-27）。
            decision = 'notify'
        with open(os.environ['GITHUB_OUTPUT'], 'a', encoding='utf-8') as out:
            out.write('decision=' + decision + '\n')
        print({'notify': '正式な配布候補を確認しました。通知へ進みます。',
               'deferred': '現在のmainの配布候補はまだ観測できないため通知しません。次の公開周期が観測します。',
               }[decision])
        return 0
    except (ObservationError, CDException, KeyError, TypeError, ValueError, OSError):
        # 失敗時に入力・URL・トークンや例外メッセージを出力しない。
        print('配布候補の確認ができないため通知しません。timerは維持します。')
        return 1


if __name__ == '__main__':
    raise SystemExit(main())
