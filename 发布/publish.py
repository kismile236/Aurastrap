"""发布新版。先 publish 出中文、英文两个 exe，再：
  python publish.py make <中文 exe> <英文 exe> <新文件夹> [一起放上去的其他文件...]
  python publish.py upload <那个文件夹>        # 传到 GitHub，所有人的极光就会收到更新
私钥在 %USERPROFILE%\\.aurastrap-signing\\private.pem。丢了就没法再推更新，泄露了别人就能冒充，所以要备份，也不能传到网上。"""
import hashlib, json, os, pathlib, re, shutil, subprocess, sys
REPO = 'kismile236/Aurastrap'
KEY = pathlib.Path.home() / '.aurastrap-signing' / 'private.pem'
SSL = shutil.which('openssl') or r'C:\Program Files\Git\mingw64\bin\openssl.exe'

def version(exe):
    q = str(exe).replace("'", "''")
    v = subprocess.run(['powershell', '-NoProfile', '-Command', f"(Get-Item -LiteralPath '{q}').VersionInfo.FileVersion"], capture_output=True, text=True).stdout.strip()
    m = re.fullmatch(r'(\d+\.\d+\.\d+)(\.0)?', v)
    if not m: sys.exit(f'看不出版本号：{exe} {v}')
    return m[1]

def make(zh, en, out, *extra):
    out = pathlib.Path(out); out.mkdir(parents=True)  # 文件夹已经有了就报错，免得混进旧文件
    v = version(zh)
    if version(en) != v: sys.exit('两个 exe 的版本号不一样')
    info = {'version': v}
    for key, src, name in (('zh', zh, f'Aurastrap-{v}.exe'), ('en', en, f'Aurastrap-{v}-English.exe')):
        b = pathlib.Path(src).read_bytes(); (out / name).write_bytes(b)
        info[key] = {'name': name, 'sha256': hashlib.sha256(b).hexdigest(), 'size': len(b)}
    (out / 'update.json').write_text(json.dumps(info, indent=2), 'utf-8', newline='\n')
    subprocess.run([SSL, 'dgst', '-sha256', '-sign', str(KEY), '-out', str(out / 'update.sig'), str(out / 'update.json')], check=True)
    for f in extra: shutil.copy(f, out)
    print('OK', v, sorted(p.name for p in out.iterdir()))

def upload(out):
    out = pathlib.Path(out); v = json.loads((out / 'update.json').read_text('utf-8'))['version']
    subprocess.run(['gh', 'release', 'create', f'v{v}', *map(str, sorted(out.iterdir())), '--repo', REPO, '--title', f'Aurastrap {v}', '--notes', f'Aurastrap {v}', '--latest'], check=True)

{'make': make, 'upload': upload}[sys.argv[1]](*sys.argv[2:])
