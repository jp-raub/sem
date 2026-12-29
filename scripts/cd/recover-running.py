#!/usr/bin/env python3
"""更新が failed-after-start で止まったあと、DBに触れず、直前に動いていた版（status の current_*）をそのまま起動し直す。

使い方（NASで。root）:
  確認だけ  : python3 -I - < recover-running.py
  実行する  : python3 -I - --confirm < recover-running.py

- 対象は phase=failed-after-start かつ blocked=true で、SEMのコンテナが止まっているときだけ。
- 起動する版は status.json の current_commit／current_image（sem-cd が前に動かしていた版）。DB・ボリュームは変更しない。
- sem-cd の状態（blocked・phase）は変えない。次の更新を試すのは、人が pause → acknowledge-failure → resume を実行したときだけ。
- 起動は sem-cd と同じ Docker.activate（compose up --force-recreate。データのマウント・空き容量は preflight と同じ検査）。バックアップは作らない。
"""
import json
import sys

sys.path.insert(0, '/opt/sem-cd')
import updater as u  # noqa: E402


def main(argv, docker_factory=None):
    confirm = '--confirm' in argv
    if set(argv) - {'--confirm'}:
        raise u.CDException('Unknown argument')
    config = u.load_config(u.CONFIG)
    with u.locked(config['state_directory']):
        updater = u.Updater(config, config['state_directory'], docker=docker_factory(config) if docker_factory else None)
        state = updater.state()
        commit, image = state.get('current_commit'), state.get('current_image')
        if not (state.get('phase') == 'failed-after-start' and state.get('blocked') is True):
            raise u.CDException('Not applicable: phase must be failed-after-start and blocked=true')
        if not (type(commit) is str and u.SHA.fullmatch(commit) and type(image) is str and u.DIGEST.fullmatch(image)):
            raise u.CDException('Not applicable: current_commit/current_image are not recorded')
        docker = updater.docker
        old = docker.container()
        if old['State']['Running']:
            raise u.CDException('Not applicable: SEM container is already running')
        inspected = json.loads(u.run(['docker', 'image', 'inspect', image]))[0]
        docker.check_image(inspected, {'commit': commit, 'image': image})
        # preflight は「動いているコンテナ」を前提にした検査（データ量・空き容量・composeのマウント）。止まったコンテナでも docker cp は読めるので、State だけ動作中として渡す。
        docker.preflight(dict(old, State=dict(old['State'], Running=True)), inspected, u.Path(config['backup_root']))
        print('OK to restart: ' + commit[:12] + ' (' + image[-19:] + ')')
        if not confirm:
            print('Dry run. Add --confirm to start it. The database is not touched; sem-cd state stays blocked.')
            return 0
        current = docker.activate({'image': image})
        result = docker.healthy(current)
        if result is True:
            print('RESULT: READY ' + commit[:12] + ' is running. sem-cd is still blocked on purpose (do not resume yet).')
            return 0
        docker.stop_failed()
        print('RESULT: NOT READY (' + str(result) + '). The container was stopped again. Inspect locally.')
        return 1


if __name__ == '__main__':
    try:
        sys.exit(main(sys.argv[1:]))
    except u.CDException as error:
        print(str(error), file=sys.stderr)
        sys.exit(1)
