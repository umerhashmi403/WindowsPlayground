"""Checks the two files that only Windows can: tools/policy-template.reg and
tools/package.ps1. Needs an elevated prompt, and Node.

    python tests\\windows\\check_tools.py

Imports the template with a made-up extension ID, compares the registry with
the extension's own schema and defaults, and deletes what it imported.
"""
import json
import os
import subprocess
import sys
import tempfile
import winreg
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.join(ROOT, 'tests', 'e2e'))
import run_e2e as R  # noqa: E402

HKLM, VIEW = winreg.HKEY_LOCAL_MACHINE, winreg.KEY_WOW64_64KEY
FORCELIST = r'SOFTWARE\Policies\Microsoft\Edge\ExtensionInstallForcelist'
EXT_ID = 'abcdefghijklmnopabcdefghijklmnop'


def values(key):
    with winreg.OpenKey(HKLM, key, 0, winreg.KEY_READ | VIEW) as k:
        return {n: (v, t) for n, v, t in (winreg.EnumValue(k, i) for i in range(winreg.QueryInfoKey(k)[1]))}


def template():
    with open(os.path.join(ROOT, 'tools', 'policy-template.reg'), encoding='utf-8') as f:
        text = f.read().replace('EXTENSION_ID', EXT_ID).replace('"API_KEY"', '"sk-test"')
    path = os.path.join(tempfile.mkdtemp(), 'policy.reg')
    with open(path, 'w', encoding='utf-8', newline='\r\n') as f:
        f.write(text)
    policy = rf'{R.EXTENSIONS_KEY}\{EXT_ID}\policy'
    try:
        done = subprocess.run(['reg', 'import', path, '/reg:64'], capture_output=True, text=True)
        R.record('the policy template imports', done.returncode == 0, done.stderr.strip())
        got = values(policy)
        with open(os.path.join(ROOT, 'extension', 'managed_schema.json'), encoding='utf-8') as f:
            schema = json.load(f)['properties']
        R.record('it sets every setting there is, and no other', set(got) == set(schema), str(set(got) ^ set(schema)))
        kinds = {'string': winreg.REG_SZ, 'integer': winreg.REG_DWORD, 'boolean': winreg.REG_DWORD}
        wrong = [n for n, (_, t) in got.items() if n in schema and t != kinds[schema[n]['type']]]
        R.record('every value has the right type', not wrong, str(wrong))
        core = os.path.join(ROOT, 'extension', 'src', 'shared', 'core.js').replace('\\', '/')
        defaults = json.loads(subprocess.run(['node', '-e', f"console.log(JSON.stringify(require('{core}').resolvePolicy({{}})))"],
                                             capture_output=True, text=True, check=True).stdout)
        differ = {n: v for n, (v, _) in got.items() if n != 'ApiKey' and n in defaults and v != defaults[n]}
        R.record('every value equals the default in the code', not differ, str(differ))
        R.record('it force-installs from the Edge store', any(v == f'{EXT_ID};https://edge.microsoft.com/extensionwebstorebase/v1/crx' for v, _ in values(FORCELIST).values()))
    finally:
        for key in (policy, rf'{R.EXTENSIONS_KEY}\{EXT_ID}'):
            try:
                winreg.DeleteKeyEx(HKLM, key, VIEW)
            except OSError:
                pass
        try:
            with winreg.OpenKey(HKLM, FORCELIST, 0, winreg.KEY_WRITE | VIEW) as k:
                winreg.DeleteValue(k, '10')
        except OSError:
            pass


def package():
    done = subprocess.run(['powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', os.path.join(ROOT, 'tools', 'package.ps1')],
                          capture_output=True, text=True)
    R.record('package.ps1 runs in Windows PowerShell', done.returncode == 0, done.stderr.strip()[:200])
    src = os.path.join(ROOT, 'extension')
    want = {}
    for folder, _, files in os.walk(src):
        for name in files:
            p = os.path.join(folder, name)
            with open(p, 'rb') as f:
                want[os.path.relpath(p, src).replace(os.sep, '/')] = f.read()
    version = json.loads(want['manifest.json'])['version']
    with zipfile.ZipFile(os.path.join(ROOT, 'dist', f'classifier-gate-{version}.zip')) as z:
        got = {i.filename: z.read(i) for i in z.infolist()}
    R.record('the package holds exactly the extension folder', got == want, str(sorted(set(got) ^ set(want)))[:200])


if __name__ == '__main__':
    template()
    package()
    sys.exit(R.finish('Windows tools'))
