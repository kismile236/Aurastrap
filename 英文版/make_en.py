"""从中文源码生成英文版源码。用法：python make_en.py <输出文件夹>
漏翻、或者中文原文改了导致对不上，都会报错停下。"""
import re, sys, shutil, pathlib
here = pathlib.Path(__file__).resolve().parent; src = here.parent; out = pathlib.Path(sys.argv[1])
CJK = re.compile('[\u2e80-\u9fff\uff00-\uffef]')
table, cur = {}, None
for l in (here / 'en.txt').read_text('utf-8').split('\n'):
    if l.startswith('#') or not l.strip(): continue
    if l.startswith('[') and l.endswith(']'): cur = table.setdefault(l[1:-1], []); continue
    a, b = l.split(' => ', 1); cur.append((a, b))
# 这些中文是程序要用的，不能翻：旧工具的进程名、判断字体有没有中文的样字
KEEP = ['Roblox多开器', '的一是中国你我人在有游戏设置']
bad = []
files = [p for p in src.glob('*') if p.suffix in ('.cs', '.xaml', '.csproj', '.ico')] + list((src / 'Core').glob('*.cs'))
for p in files:
    rel = p.relative_to(src).as_posix(); dst = out / rel; dst.parent.mkdir(parents=True, exist_ok=True)
    if p.suffix == '.ico': shutil.copy(p, dst); continue
    s = p.read_text('utf-8-sig')
    # 先去掉注释，免得注释里的中文干扰检查
    s = re.sub(r'<!--.*?-->', '', s, flags=re.S) if p.suffix != '.cs' else re.sub(r'(?m)(^|\s)//.*$', '', s)
    if p.suffix == '.csproj': s = s.replace('极光 Aurastrap', 'Aurastrap')
    for a, b in sorted(table.get(rel, []), key=lambda x: -len(x[0])):
        if a not in s: bad.append(f'{rel}: 找不到 {a}')
        s = s.replace(a, b)
    for i, l in enumerate(s.split('\n'), 1):
        t = l
        for k in KEEP: t = t.replace(k, '')
        if CJK.search(t): bad.append(f'{rel}:{i}: 还有中文 {l.strip()[:160]}')
    dst.write_text(s, 'utf-8')
if bad: print('\n'.join(bad)); sys.exit(1)
print('OK', len(files))
