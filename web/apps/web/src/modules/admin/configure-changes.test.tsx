// The summary before something is published (S1.74d2; FR-ADM-NAV-04, FR-ADM-NAV-07, R-2082).
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, screen, within } from '@testing-library/react';
import { VersionChangesPanel } from './configure-changes';
import { UsesFold, UsesPanel } from './configure-uses';
import type { VersionChangeSummary } from '../../api/configure-changes';
import { json, shell, show as render } from './access-test-support';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

function show(answer: VersionChangeSummary | null, kind: 'route' | 'template' | 'policy' = 'policy') {
  const asked: string[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    asked.push(url);
    return answer ? json(answer) : json({ title: 'errors.unexpected' }, 500);
  }));
  render('/', '/', <VersionChangesPanel kind={kind} versionId="v2" />, shell([]));
  return asked;
}

describe('FR-ADM-NAV-07 the summary before something is published', () => {
  it('lists where, what is in force and what is new', async () => {
    const asked = show({ against: 1, changes: [{ path: 'days', before: '20', after: '25' }, { path: 'line 3', before: null, after: 'Dear' }], more: true });
    const table = await screen.findByRole('table', { name: 'What this changes' });
    expect(within(table).getAllByRole('row').map((r) => r.textContent)).toEqual(['WhereBeforeNew', 'days2025', 'Line 3(nothing)Dear']);
    expect(screen.getByText('There are more changes than are listed here.')).toBeTruthy();
    expect(screen.getByText('Compared with version 1, the latest version:')).toBeTruthy(); // a policy's latest version need not be the one in force
    expect(asked).toEqual(['/api/hrm/policy-versions/v2/changes']);
  });

  it('says that a first version is all new, and that an equal one changes nothing', async () => {
    show({ against: null, changes: [{ path: 'days', before: null, after: '20' }], more: false }, 'route');
    expect(await screen.findByText('This is the first version, so everything in it is new.')).toBeTruthy();
    expect(screen.queryByRole('table')).toBeNull();
    cleanup();
    show({ against: 4, changes: [], more: false }, 'template');
    expect(await screen.findByText(/the content is the same as in version 4/)).toBeTruthy();
  });

  it('does not stop the person when it cannot be loaded', async () => {
    show(null);
    expect(await screen.findByText(/The summary could not be loaded/)).toBeTruthy();
  });
});

describe('FR-ADM-NAV-06 what uses an object', () => {
  const serve = (answer: unknown) => { const asked: string[] = []; vi.stubGlobal('fetch', vi.fn(async (url: string) => { asked.push(url); return answer ? json(answer) : json({ title: 'errors.unexpected' }, 500); })); return asked; };

  it('names what the person may read, and counts the rest', async () => {
    serve([{ usedBy: 'approval_route', count: 3, names: [{ en: 'Leave' }, { en: 'Loans' }] }, { usedBy: 'person', count: 1, names: [] }]);
    render('/', '/', <UsesPanel kind="role" id="r1" />, shell([]));
    expect((await screen.findAllByRole('listitem')).map((i) => i.textContent)).toEqual(['3 approval routes: Leave, Loans and 1 more', '1 person']);
  });

  it('is asked for only when the folded part is opened, and says when nothing uses it', async () => {
    const asked = serve([]);
    render('/', '/', <UsesFold kind="policy" id="p1" />, shell([]));
    expect(asked).toEqual([]);
    const fold = screen.getByText('Where it is used').closest('details')!;
    fold.open = true;
    fireEvent(fold, new Event('toggle'));
    expect(await screen.findByText('Nothing found that uses it.')).toBeTruthy();
    expect(asked).toEqual(['/api/hrm/policies/p1/uses']);
  });

  it('says that it could not be loaded, so nobody takes silence for "not used"', async () => {
    serve(null);
    render('/', '/', <UsesPanel kind="field" id="f1" />, shell([]));
    expect(await screen.findByText(/What uses it could not be loaded/)).toBeTruthy();
  });
});
