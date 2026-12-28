"""Shorthand of automatic test names in a source of make_cases.py.
'~Class:part' becomes the full .NET test name, '@file.test.tsx:part' the full title of a web test.
Use: python3 expand.py part1.py part2.py ... ../source/<name>.py"""
import os, re, sys
sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from make_cases import tests
net, web = tests()
s, bad = ''.join(open(f, encoding='utf-8').read() for f in sys.argv[1:-1]), []


def dotnet(m):
    hit = [n for n, c, _ in net if c == m.group(2) and m.group(3) in n and n not in ('InitializeAsync', 'DisposeAsync', 'Dispose')]
    if not hit:
        bad.append(m.group(0))
        return m.group(0)
    return repr(f'{m.group(2)}.{([h for h in hit if h.startswith(m.group(3))] or hit)[0]}')


def page(m):
    hit = [t for f, t in web if f.endswith('/' + m.group(2)) and m.group(3) in t]
    if not hit:
        bad.append(m.group(0))
    return repr(f'{m.group(2)} :: {hit[0]}') if hit else m.group(0)


s = re.sub(r"(['\"])~(\w+):(\w*)\1", dotnet, s)
s = re.sub(r"(['\"])@([\w.-]+\.tsx?):([^'\"]*)\1", page, s)
print('unresolved', bad)
open(sys.argv[-1], 'w', encoding='utf-8').write(s)
