// Gap part G2 (R-3255, R-3256): the two faults that left lists short and fields empty, looked for over the whole of the web application so that the next one is found by the build.
// 1. A fixed first page used as "the list": every fixed `limit` or `pageSize` in the source stands on the reviewed list below with what it is. A list to choose from is read with
//    `everyPage`, `everyRow`, `allNumbered` or `byOffset` (api/every-page.ts), or is searched on the server.
// 2. A field that names another record and that nobody can fill: the shared form shows such a field as read-only unless the screen gives it an editor (`recordEditor`).
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join, relative } from 'node:path';
import { describe, expect, it } from 'vitest';

const ROOT = __dirname;
const GENERATED = join(ROOT, '../../../generated/metadata');

function sources(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const path = join(dir, name);
    if (statSync(path).isDirectory()) return sources(path);
    return /\.tsx?$/.test(name) && !/\.test\.tsx?$/.test(name) ? [path] : [];
  });
}

const FILES = sources(ROOT).map((path) => ({ path: relative(ROOT, path).replaceAll('\\', '/'), text: readFileSync(path, 'utf8') }));
const FIXED = /\b(?:limit|pageSize)\b\s*[:=]\s*'?\d{2,}|\b(?:limit|pageSize)=\d+/;

const SEARCH = 'search: the first matches of what was typed; typing more narrows it';
const PAGED = 'every page: read page after page until the list ends';
const OWN = 'own: the records of one person or one record, or the newest few of a history';
const WORK = 'work list: a screen of requests or results, not a list a value is chosen from (reported with gap part G2)';
const NOT_A_LIST = 'not a page size of a list';
const BATCH = 'batch: how many are handled per call of a command';

/** file → how many lines hold a fixed page size, and why none of them cuts a list short that a person chooses from. */
const REVIEWED: Record<string, [number, string]> = {
  'api/access.ts': [1, OWN],
  'api/attendance-requests.ts': [1, WORK],
  'api/checklists.ts': [3, WORK],
  'api/company.ts': [1, PAGED],
  'api/compliance.ts': [1, WORK],
  'api/contributions.ts': [1, WORK],
  'api/devices.ts': [1, WORK],
  'api/employees.ts': [10, OWN],
  'api/funds.ts': [1, WORK],
  'api/imports.ts': [1, WORK],
  'api/learning.ts': [1, WORK],
  'api/leave-ledger.ts': [1, OWN],
  'api/leave-types.ts': [1, PAGED],
  'api/loans.ts': [1, PAGED],
  'api/numbering.ts': [1, PAGED],
  'api/payments.ts': [1, OWN],
  'api/performance.ts': [2, PAGED],
  'api/phones.ts': [1, OWN],
  'api/policies.ts': [1, PAGED],
  'api/positions.ts': [1, OWN],
  'api/privacy.ts': [1, WORK],
  'api/recruitment-flow.ts': [1, WORK],
  'api/recruitment-reports.ts': [1, WORK],
  'api/recruitment.ts': [1, SEARCH],
  'api/returns.ts': [2, WORK],
  'api/salary.ts': [3, PAGED],
  'api/self.ts': [2, WORK],
  'api/separations.ts': [3, WORK],
  'api/settlements.ts': [1, PAGED],
  'api/sod.ts': [1, WORK],
  'api/talent.ts': [1, SEARCH],
  'api/timesheets.ts': [1, PAGED],
  'api/talent.ts': [1, SEARCH],
  'api/training.ts': [2, WORK],
  'api/users.ts': [2, OWN],
  'modules/admin/branding.tsx': [1, NOT_A_LIST],
  'modules/admin/security-audit.tsx': [1, SEARCH],
  'modules/hr/employee-bulk.tsx': [2, BATCH],
  'modules/hr/employee-numbers.ts': [1, PAGED],
  'modules/hr/employee-pickers.tsx': [1, SEARCH],
  'modules/hr/employees.tsx': [1, PAGED],
  'modules/hr/positions-tools.tsx': [2, BATCH],
  'modules/hrm/assets-item.tsx': [1, SEARCH],
  'modules/hrm/attendance-overtime.tsx': [1, WORK],
  'modules/hrm/attendance-own.tsx': [2, SEARCH],
  'modules/hrm/attendance-penalties.tsx': [1, PAGED],
  'modules/hrm/leave-my.tsx': [1, OWN],
  'modules/hrm/privacy-new.tsx': [1, SEARCH],
  'modules/hrm/rosters.tsx': [1, PAGED],
  'modules/hrm/talent-parts.tsx': [2, SEARCH],
  'modules/hrm/task-dependencies.tsx': [1, SEARCH],
  'modules/hrm/tasks-widgets.tsx': [1, OWN],
  'modules/hrm/team.tsx': [1, PAGED],
  'modules/hrm/timesheets-projects.tsx': [1, SEARCH],
  'platform/api.ts': [3, WORK],
  'platform/audit.tsx': [1, WORK],
  'shell/TopBar.tsx': [1, OWN],
};

describe('R-3255 no list to choose from is cut at a fixed first page', () => {
  it('knows every fixed page size in the source', () => {
    const found = Object.fromEntries(FILES.map((f) => [f.path, f.text.split('\n').filter((l) => FIXED.test(l)).length] as const).filter(([, n]) => n > 0));
    expect(found, 'A new fixed page size: read every page (api/every-page.ts) or search on the server; only then add it to REVIEWED with the reason').toEqual(
      Object.fromEntries(Object.entries(REVIEWED).map(([file, [n]]) => [file, n])));
  });
});

interface Field { field: string; references?: string }

describe('R-3256 every field of a form that names another record can be filled', () => {
  it('gives each such field an editor', () => {
    const missing: string[] = [];
    for (const file of FILES.filter((f) => f.text.includes('<FormPage'))) {
      const tables = [...file.text.matchAll(/@erp\/generated\/metadata\/([\w.]+)\.json/g)].map((m) => m[1] as string);
      const listed = new Set([...file.text.matchAll(/(?:fields=\{|FIELDS\s*=\s*)[^[\n]*((?:\[[^\]]*\][\s:]*)+)/g)].flatMap((m) => [...(m[1] as string).matchAll(/'(\w+)'/g)].map((x) => x[1] as string)));
      for (const table of tables) {
        const metadata = JSON.parse(readFileSync(join(GENERATED, `${table}.json`), 'utf8')) as { fields: Field[] };
        for (const f of metadata.fields) {
          if (!f.references || f.references === 'org.companies' || !listed.has(f.field)) continue;
          if (!new RegExp(`(?:^|[\\s{,])${f.field}\\s*(?::|,|\\})`, 'm').test(file.text.replace(/fields=\{.*$/gm, ''))) missing.push(`${file.path}: ${table}.${f.field}`);
        }
      }
    }
    expect(missing).toEqual([]);
  });

  it('reads the fields of every form', () => {
    const blind = FILES.filter((f) => f.text.includes('<FormPage') && !/fields=\{|FIELDS\s*=/.test(f.text)).map((f) => f.path);
    expect(blind, 'a form without a field list is not checked: list its fields').toEqual([]);
  });
});
