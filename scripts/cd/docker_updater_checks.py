#!/usr/bin/env python3
"""Real Docker/Compose fixture for CI only; synthetic isolated resources.

Production has no local-image bypass. Only this test adapter supplies the PR-local
image instead of GHCR, so candidate/metadata API validation is tested separately.
"""
import argparse
import json
import os
from pathlib import Path
import shutil
import sys
import tarfile
import tempfile
import time

from updater import Docker, Updater, CDException, MIGRATION_HELD, SETUP_HELD, atomic_json, run, hash_file
from updater_checks import Source
from initialize import prepare, escape_dollars, runtime_environment


def main():
    parser=argparse.ArgumentParser();parser.add_argument('--image',required=True)
    image=parser.parse_args().image
    root=Path(tempfile.mkdtemp(prefix='sem-cd-docker-',dir='/root'))
    project='sem-cd-fixture-'+str(os.getpid())
    volume=project+'-data'
    restore_volume=project+'-restore'
    compose=root/'compose.json'
    command=['docker','compose','-p',project,'-f',str(compose)]
    stage='create fixture'
    try:
        run(['docker','volume','create',volume])
        run(['docker','volume','create',restore_volume])
        atomic_json(compose,escape_dollars({'services':{'sem':{'image':image,'volumes':[volume+':/data'],
                    'environment':{'Smtp__Password':'synthetic$literal${NOT_AN_ENV}'},
                    'restart':'unless-stopped','cap_drop':['ALL'],'security_opt':['no-new-privileges:true']}},
                    'volumes':{volume:{'external':True,'name':volume}}}))
        config=dict(project=project,service='sem',project_directory=str(root),compose_files=[str(compose)],
                    env_file=None,data_type='volume',data_source=volume,backup_root=str(root/'backups'),state_directory=str(root))
        (root/'backups').mkdir()
        engine=Docker(config,root)
        stage='start synthetic Compose service'
        run(command+['up','-d','--no-build'])
        stage='inspect synthetic Compose service'
        current=engine.container()
        stage='initial synthetic health'
        assert engine.healthy(current),'Initial synthetic application not ready'
        stage='seed synthetic data and key-directory file'
        # Health-only startup need not materialize a Data Protection key ring.
        # This non-key-*.xml fixture is deliberately not a usable authentication key.
        run(['docker','exec',current['Id'],'sh','-c',
             'printf synthetic-cd-data > /data/cd-sentinel; printf synthetic-key-file > /data/keys/cd-fixture.bin; '
             'chmod 600 /data/cd-sentinel /data/keys/cd-fixture.bin'])
        stage='hash seeded synthetic data and key-directory files'
        before=run(['docker','exec',current['Id'],'sh','-c','sha256sum /data/cd-sentinel /data/keys/*']).decode()
        stage='seed unreadable legacy directory without changing application permissions'
        # A realistic preserved legacy file that the non-root application cannot read.
        # Only the isolated fixture helper has DAC_OVERRIDE; SEM keeps cap_drop ALL.
        run(['docker','run','--rm','--network','none','--user','0',
             '--cap-drop','ALL','--cap-add','DAC_OVERRIDE','--security-opt','no-new-privileges:true',
             '--entrypoint','sh','-v',volume+':/data',image,'-c',
             'mkdir -m 700 /data/cd-root-private; printf synthetic-root-private > /data/cd-root-private/fixture.bin; '
             'chmod 600 /data/cd-root-private/fixture.bin'])
        try:
            run(['docker','exec',current['Id'],'du','-sk','/data'])
        except CDException:
            pass
        else:
            raise AssertionError('Legacy non-root du failure was not reproduced')
        # Exercise actual root-owned initial capture, including literal '$' secrets.
        stage='capture existing configuration'
        prepare([str(compose)],None,project,root/'backups',root/'config',root/'control')
        config=json.loads((root/'config'/'config.json').read_text())
        control=root/'control'
        captured=json.loads(Docker(config,control).compose('config','--format','json'))
        assert runtime_environment(captured['services']['sem']['environment'])['Smtp__Password']=='synthetic$literal${NOT_AN_ENV}'
        initial=json.loads((control/'status.json').read_text())
        assert initial['paused'] and not initial['blocked']
        engine=Docker(config,control)

        class LocalImageEngine(Docker):
            def pull(self,c):
                return json.loads(run(['docker','image','inspect',image]))[0]
            def activate(self,c):
                return super().activate({**c,'image':image})

        updater=Updater(config,control,Source(),LocalImageEngine(config,control))
        updater.interval=0; updater.wake_path=control/"no-wake"   # 合成の検査は、tickごとに確認する前提（間隔の検査は updater_checks.py）
        atomic_json(updater.path,dict(paused=False,blocked=False,phase='ready'))
        stage='update and preserve data'
        updater.tick()
        state=updater.state()
        assert state['phase']=='ready' and not state['blocked'],state['phase']+': '+state.get('message','')
        updated=engine.container()
        assert updated['Id']!=current['Id'],'Container was not regenerated'
        assert before==run(['docker','exec',updated['Id'],'sh','-c','sha256sum /data/cd-sentinel /data/keys/*']).decode()
        backup=Path(state['backup'])
        assert (backup/'old-image.tar').stat().st_size>0
        checks=json.loads((backup/'SHA256SUMS.json').read_text())
        assert all(hash_file(backup/name)==digest for name,digest in checks.items())
        with tarfile.open(backup/'data.tar') as archive:
            sentinel=next(m for m in archive if m.name.rstrip('/').endswith('cd-sentinel'))
            assert sentinel.mode & 0o777==0o600 and sentinel.uid!=0
            assert archive.extractfile(sentinel).read()==b'synthetic-cd-data'
            private=next(m for m in archive if m.name.endswith('cd-root-private/fixture.bin'))
            assert private.uid==0 and private.mode & 0o777==0o600
            assert archive.extractfile(private).read()==b'synthetic-root-private'

        stage='restore backup into separate volume'
        # Restore stopped full data into a distinct empty volume, not back over source.
        run(['docker','run','--rm','--user','0','--network','none','--entrypoint','sh',
             '-v',restore_volume+':/restore','-v',str(backup)+':/backup:ro',image,'-c','tar -xf /backup/data.tar -C /restore'])
        restored=run(['docker','run','--rm','--user','0','--network','none','--entrypoint','sh',
             '-v',restore_volume+':/data:ro',image,'-c','sha256sum /data/cd-sentinel /data/keys/*']).decode()
        assert before==restored,'Restored sentinel/keys differ'
        private_restored=run(['docker','run','--rm','--user','0','--network','none','--entrypoint','sh',
             '-v',restore_volume+':/data:ro',image,'-c',
             'test "$(stat -c %u:%a /data/cd-root-private/fixture.bin)" = 0:600 && cat /data/cd-root-private/fixture.bin'])
        assert private_restored==b'synthetic-root-private','Restored private legacy file differs'

        stage='failed-health stop and no replay'
        # Simulated post-start failure must stop and block candidate; never replay on tick.
        class FailedHealth(LocalImageEngine):
            def healthy(self,c,progress=None):return False
        # Avoid timestamp-directory collision while running a second synthetic update.
        time.sleep(1.1)
        updater.docker=FailedHealth(config,control)
        state['current_image']=None;atomic_json(updater.path,state)
        updater.tick()
        assert updater.state()['phase']=='failed-after-start' and updater.state()['blocked']
        assert not engine.container()['State']['Running']
        previous=updater.path.read_bytes()
        updater.tick()
        assert updater.path.read_bytes()==previous,'Blocked deployment was replayed'
        stage='migration-held is blocked but not failed, candidate stays running'
        class HeldHealth(LocalImageEngine):
            def healthy(self,c,progress=None):return MIGRATION_HELD
            # The candidate digest is synthetic: resolve it to the PR-local image (metadata is checked in updater_checks).
            check_image=staticmethod(lambda inspected,c:None)
            def candidate_ready(self,commit,ref):
                assert ref==Source().c['image']
                return super().candidate_ready(commit,image)
        class NotReadyHeld(HeldHealth):
            def candidate_ready(self,commit,ref):return False
        time.sleep(1.1)
        # The failed-health scenario above stopped the candidate; preflight requires a running existing SEM.
        run(['docker','start',engine.container()['Id']])
        assert engine.container()['State']['Running'],'Fixture could not restart the stopped candidate'
        updater.docker=HeldHealth(config,control)
        atomic_json(updater.path,dict(paused=False,blocked=False,phase='ready',current_image=None))
        updater.tick()
        held=updater.state()
        assert held['phase']=='migration-held' and held['blocked'],held['phase']
        assert engine.container()['State']['Running'],'Held candidate must not be stopped or rolled back'
        held_id=engine.container()['Id']
        stage='migration-held stays blocked while the candidate is not ready'
        updater.docker=NotReadyHeld(config,control)
        previous=updater.path.read_bytes()
        updater.tick()
        assert updater.path.read_bytes()==previous,'Held deployment was replayed or released while not ready'
        stage='migration-held auto-resumes once the running candidate is ready'
        assert engine.healthy(engine.container()),'Held synthetic application not ready'
        updater.docker=HeldHealth(config,control)
        updater.tick()
        resumed=updater.state()
        assert resumed['phase']=='ready' and not resumed['blocked'],resumed['phase']
        assert resumed['current_commit']==Source().c['commit'] and resumed['current_image']==Source().c['image']
        updater.tick()
        assert engine.container()['Id']==held_id,'Resumed deployment was replayed'
        assert updater.state()['phase']=='up-to-date' and not updater.state()['blocked']
        stage='setup-pending is blocked but not failed, candidate stays running'
        class SetupHeldHealth(LocalImageEngine):
            def healthy(self,c,progress=None):return SETUP_HELD
        time.sleep(1.1)
        updater.docker=SetupHeldHealth(config,control)
        atomic_json(updater.path,dict(paused=False,blocked=False,phase='ready',current_image=None))
        updater.tick()
        pending=updater.state()
        assert pending['phase']=='setup-pending' and pending['blocked'],pending['phase']
        assert engine.container()['State']['Running'],'Setup-pending candidate must not be stopped or rolled back'
        previous=updater.path.read_bytes()
        updater.tick()
        assert updater.path.read_bytes()==previous,'Setup-pending deployment was replayed or auto-released'
        print('Real Docker: container regeneration, volume/key retention, archive hashes/ownership, isolated restore, failed-health stop/block, migration-held (blocked, running, auto-resume only when the candidate is running and ready), no replay: passed')
    except Exception as error:
        # Fixed stage and exception type only; no environment, logs or config.
        print('::error::Synthetic Docker fixture failed at '+stage+' ('+type(error).__name__+')'+(': '+str(error) if isinstance(error, __import__('updater').CDException) else ''),flush=True)
        raise
    finally:
        # Only this fixture project/volumes; production updater never runs down -v.
        try:run(command+['down','--remove-orphans'])
        finally:
            for name in (volume,restore_volume):
                try:run(['docker','volume','rm',name])
                except Exception:pass
            shutil.rmtree(root,ignore_errors=True)


if __name__=='__main__':main()
