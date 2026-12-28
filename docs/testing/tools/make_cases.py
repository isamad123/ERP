#!/usr/bin/env python3
"""Makes the test case spreadsheet and its CSV copy from one source file.

    pip install openpyxl==3.1.5
    python3 docs/testing/tools/make_cases.py docs/testing/tools/source/leave.py [--check]

Output: docs/testing/cases/<NAME>.xlsx (sheets Cases, Coverage, How to use) and <NAME>.csv (the rows of Cases). --check writes nothing.
The source is a Python file, see source/leave.py. It sets:
  NAME      file name of the output, for example "leave"
  PREFIX    of the case numbers, for example "LVE"
  TITLE     for example "Test cases: Leave and holidays"
  CHAPTER   title of the chapter whose difference numbers are used
  CASES     list made by c(function, requirements, title, role, preparation, steps, expected, via=, area=, prio=, auto=[...])
            function starts with two digits that give the order ("07 Approval"); requirements are separated by commas;
            auto holds test names: "Class.method" for .NET, "file.test.tsx :: title" for web and phone; every name is looked up, an unknown one stops the run
  GAPS      requirement -> text for the column Gap; every requirement of the chapter must be a key and have at least one case
  PARTIAL   requirement -> regular expression: a requirement shared with other chapters counts only tests whose name or file matches
  EXPECTED_FAIL  title of a case -> number of the difference it shows
  HOWTO     blocks: ("h", heading), ("p", text), ("t", [header cells], [rows])
"""
import csv, glob, importlib.util, os, re, sys

sys.dont_write_bytecode = True
from collections import Counter
from openpyxl import Workbook
from openpyxl.styles import Alignment, Border, Font, PatternFill, Side
from openpyxl.utils import get_column_letter as L
from openpyxl.worksheet.datavalidation import DataValidation

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), '..', '..', '..')) + '/'
HEAD = ['Case number', 'Function', 'Requirement', 'Title', 'Role', 'Preparation', 'Steps', 'Expected result', 'Tested through', 'Test area',
        'Priority', 'Automatic test', 'Result', 'Version', 'Date', 'Tester', 'Evidence', 'Fault number']


def read(path):
    with open(path, encoding='utf-8') as f:
        return f.read()


def tests():
    """Every automatic test: .NET (method, class, file) and web or phone (file, title)."""
    net, web = [], []
    method = re.compile(r'public (?:async )?(?:static )?(?:Task|void|ValueTask)\s+(\w+)\s*\(')
    kind = re.compile(r'(?:public|internal)\s+(?:sealed |static |abstract |partial )*class ([A-Z]\w+)')
    for f in glob.glob(ROOT + 'tests/**/*.cs', recursive=True):
        if '/obj/' in f or '/bin/' in f:
            continue
        s = read(f)
        if 'public ' not in s:
            continue
        main = next((k for k in kind.findall(s) if k.endswith('Tests')), None)
        if main:
            net += [(m, main, f.replace(ROOT, '')) for m in method.findall(s)]
    title = re.compile(r"\b(?:it|test)(?:\.each\([^\n]*?\))?\(\s*(['\"`])((?:\\.|(?!\1).)*)\1", re.S)
    files = glob.glob(ROOT + 'web/**/src/**/*.test.ts*', recursive=True) + glob.glob(ROOT + 'web/apps/web/e2e/*.ts') + glob.glob(ROOT + 'mobile/**/src/**/*.test.ts*', recursive=True)
    for f in files:
        if 'node_modules' not in f:
            web += [(f.replace(ROOT, ''), m.group(2).replace('\\', '')) for m in title.finditer(read(f))]
    return net, web


def find(name, net, web):
    name = name.replace('\\', '')
    if ' :: ' in name:
        file, title = name.split(' :: ', 1)
        hit = [f for f, t in web if t == title and (f == file or f.endswith('/' + file))]
        return f'{hit[0]} :: {title}' if hit else None
    hit = [k for m, k, _ in net if m == name.split('.')[-1] and ('.' not in name or k == name.split('.')[0])]
    return f'{hit[0]}.{name.split(".")[-1]}' if hit else None


def naming(req, src, rows, net, web):
    """The automatic tests that name a requirement, plus those its cases name."""
    out, only = set(), src.PARTIAL.get(req)
    ok = lambda text: only is None or re.search(only, text, re.I)
    for m, k, f in net:
        if re.search(re.escape(req.replace('-', '_')) + r'(?!\d)', m) and ok(f + ' ' + m):
            out.add(f'{k}.{m}')
    short = req.replace('FR-HRM-', '')
    for f, t in web:
        if re.search(r'(?<![\w-])(?:' + re.escape(req) + '|' + re.escape(short) + r')(?!\d)', t) and ok(f + ' ' + t):
            out.add(f'{f} :: {t}')
    for r in rows:
        if req in [x.strip() for x in r[2].split(',')] and r[11] != 'by hand':
            out |= set(r[11].split('\n'))
    return sorted(out)


FONT = Font(name='Arial', size=10)
BOLD = Font(name='Arial', size=10, bold=True, color='FFFFFF')
DARK, YELLOW = PatternFill('solid', fgColor='0C1F3A'), PatternFill('solid', fgColor='FFF9E5')
LINE = Side(style='thin', color='D0D5DD')
BOX = Border(top=LINE, bottom=LINE, left=LINE, right=LINE)
TOP = Alignment(wrap_text=True, vertical='top')


def lines(value, width):
    return sum(-(-max(1, len(x)) // max(1, int(width))) for x in str(value or '').split('\n'))


def printing(ws):
    ws.page_setup.orientation, ws.page_setup.paperSize = 'landscape', 8
    ws.page_setup.fitToWidth, ws.page_setup.fitToHeight = 1, 0
    ws.sheet_properties.pageSetUpPr.fitToPage = True


def table(ws, header, data, widths, yellow_from=99):
    ws.append(header)
    for r in data:
        ws.append(r)
    for i, w in enumerate(widths, 1):
        ws.column_dimensions[L(i)].width = w
    for c in ws[1]:
        c.fill, c.font, c.border, c.alignment = DARK, BOLD, BOX, Alignment(wrap_text=True, vertical='center')
    ws.row_dimensions[1].height = 30
    for row in ws.iter_rows(min_row=2):
        for c in row:
            c.font, c.border, c.alignment = FONT, BOX, TOP
            if c.column >= yellow_from:
                c.fill = YELLOW
        ws.row_dimensions[row[0].row].height = min(409, 13.2 * max(lines(c.value, w * 1.05) for c, w in zip(row, widths)) + 4)
    ws.auto_filter.ref = f'A1:{L(len(header))}{ws.max_row}'
    ws.print_title_rows = '1:1'
    printing(ws)


def howto(ws, src, rows):
    widths = [26, 30, 22, 22, 20, 20, 18, 18, 24, 30]
    for i, w in enumerate(widths, 1):
        ws.column_dimensions[L(i)].width = w
    ws.append([src.TITLE])
    ws['A1'].font = Font(name='Arial', size=16, bold=True)
    area, auto = Counter(r[9] for r in rows), sum(r[11] != 'by hand' for r in rows)
    fails = sorted((r[0], r[3], src.EXPECTED_FAIL[r[3]]) for r in rows if r[3] in src.EXPECTED_FAIL)
    blocks = [('p', f'{len(rows)} cases for {len({r[1] for r in rows})} functions: {area["functional"]} functional, {area["access"]} about access, {area["concurrency"]} about '
                    f'simultaneous use. For {auto} cases an automatic test checks the same rule; {len(rows) - auto} are by hand only.')] + list(src.HOWTO)
    if fails:
        blocks += [('h', 'Cases that are expected to fail in this version'), ('p', f'The numbers are the differences listed at the end of the chapter "{src.CHAPTER}".'),
                   ('t', ['Case', 'Title', 'Difference'], [list(x) for x in fails])]
    for b in blocks:
        if b[0] == 'h':
            ws.append([])
            ws.append([b[1]])
            ws.cell(ws.max_row, 1).font = Font(name='Arial', size=13, bold=True)
        elif b[0] == 'p':
            ws.append([b[1]])
            n = ws.max_row
            ws.merge_cells(start_row=n, start_column=1, end_row=n, end_column=9)
            ws.cell(n, 1).font, ws.cell(n, 1).alignment = FONT, TOP
            ws.row_dimensions[n].height = 13.5 * lines(b[1], 185) + 3
        else:
            for i, r in enumerate([b[1]] + b[2]):
                ws.append(r)
                cells = ws[ws.max_row][:len(b[1])]
                for c in cells:
                    c.border, c.alignment, c.font = BOX, TOP, FONT if i else BOLD
                    if not i:
                        c.fill = DARK
                ws.row_dimensions[ws.max_row].height = 13.2 * max(lines(c.value, w) for c, w in zip(cells, widths)) + 4
    ws.sheet_view.showGridLines = False
    printing(ws)


def main():
    path = next(a for a in sys.argv[1:] if not a.startswith('--'))
    spec = importlib.util.spec_from_file_location('source', path)
    src = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(src)
    for name, empty in (('PARTIAL', {}), ('EXPECTED_FAIL', {}), ('HOWTO', [])):
        if not hasattr(src, name):
            setattr(src, name, empty)
    net, web = tests()
    faults, rows = [], []
    for i, (function, reqs, title, role, prep, steps, expected, via, area, prio, auto) in enumerate(sorted(src.CASES, key=lambda x: x[0]), 1):
        names = []
        for a in auto:
            hit = find(a, net, web)
            names.append(hit or a)
            if not hit:
                faults.append(f'{title}: no such automatic test: {a}')
        rows.append([f'{src.PREFIX}-{i:03d}', function[3:], reqs, title, role, prep, steps, expected, via, area, prio, '\n'.join(names) or 'by hand'] + [''] * 6)
        if via not in ('web', 'phone', 'server') or area not in ('functional', 'access', 'concurrency') or prio not in ('critical', 'high', 'medium', 'low'):
            faults.append(f'{title}: wrong word in tested through, test area or priority')
    double = [t for t, n in Counter(r[3] for r in rows).items() if n > 1]
    used = {x.strip() for r in rows for x in r[2].split(',')}
    faults += [f'title used twice: {t}' for t in double] + [f'expected to fail, but no such case: {t}' for t in src.EXPECTED_FAIL if t not in {r[3] for r in rows}]
    faults += [f'{x} has cases but no line in GAPS' for x in sorted(used - set(src.GAPS))] + [f'{x} has no case' for x in src.GAPS if x not in used]
    register = {}
    for r in csv.DictReader(read(ROOT + 'docs/registers/requirements.csv').lstrip('\ufeff').splitlines()):
        register[r['id']] = r
    faults += [f'{x} is not in requirements.csv' for x in src.GAPS if x not in register]
    for f in sorted({r[1] for r in rows}):
        kinds = {r[9] for r in rows if r[1] == f}
        if 'access' not in kinds:
            print(f'note: {f} has no access case')
    if faults:
        sys.exit('\n'.join(faults))
    coverage = []
    for req, gap in src.GAPS.items():
        cases, auto = [r[0] for r in rows if req in [x.strip() for x in r[2].split(',')]], naming(req, src, rows, net, web)
        shown = auto if len(auto) <= 12 else auto[:12] + [f'... and {len(auto) - 12} more that name {req}']
        coverage.append([req, register[req]['release'], register[req]['summary'], len(cases), ', '.join(cases), len(auto), '\n'.join(shown), gap])
    area = Counter(r[9] for r in rows)
    print(f'{src.NAME}: {len(rows)} cases, {len({r[1] for r in rows})} functions, {dict(area)}, automatic {sum(r[11] != "by hand" for r in rows)}, '
          f'requirements {len(coverage)}, expected to fail {len(src.EXPECTED_FAIL)}')
    if '--check' in sys.argv:
        return
    wb = Workbook()
    ws = wb.active
    ws.title = 'Cases'
    table(ws, HEAD, rows, [11, 18, 17, 28, 20, 40, 52, 48, 10, 12, 10, 46, 12, 12, 12, 14, 20, 12], 13)
    ws.freeze_panes = 'E2'
    dv = DataValidation(type='list', formula1='"passed,failed,blocked,not run"', allow_blank=True)
    ws.add_data_validation(dv)
    dv.add(f'M2:M{len(rows) + 1}')
    ws2 = wb.create_sheet('Coverage')
    table(ws2, ['Requirement', 'Release', 'What it asks', 'Number of cases', 'Cases', 'Number of automatic tests', 'Automatic tests', 'Gap'], coverage, [17, 9, 56, 10, 34, 11, 80, 48])
    ws2.freeze_panes = 'B2'
    howto(wb.create_sheet('How to use'), src, rows)
    wb.properties.title, wb.properties.creator = src.TITLE, 'Release 1 test'
    os.makedirs(ROOT + 'docs/testing/cases', exist_ok=True)
    wb.save(ROOT + f'docs/testing/cases/{src.NAME}.xlsx')
    with open(ROOT + f'docs/testing/cases/{src.NAME}.csv', 'w', encoding='utf-8-sig', newline='') as f:
        w = csv.writer(f, lineterminator='\n')
        w.writerow(HEAD)
        w.writerows(rows)


if __name__ == '__main__':
    main()
