// S1.100 item 4 (FR-HRM-ATT-07): changing name, unit and dates of a draft roster. What is sent (only what changed, with the version read), refusals with and without a text, an answer that never came and a
// second press, somebody else's change, a published roster, days that fix unit and dates, and a date typed only halfway.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import type { Roster } from '@erp/generated/api/hrm';
import { setWriteConfirmation } from '../../api/client';
import { COMPANY, json, problem, sent, serve, shell, show } from './leave-test-kit';
import RostersScreen from './rosters';

const ROSTER = { id: 'r1', companyId: COMPANY, name: 'March', orgUnitId: 'u1', periodStart: '2026-03-02', periodEnd: '2026-03-08', status: 'draft', rowVersion: 3 } as Roster;
const UNITS = { items: [{ id: 'u1', code: 'OPS', nameI18n: { en: 'Operations' } }, { id: 'u2', code: 'LAB', nameI18n: { en: 'Laboratory' } }] };
const LINE = { id: 'l1', companyId: COMPANY, rosterId: 'r1', employmentId: 'e1', workDate: '2026-03-02', shiftId: 's1', dayType: 'working', rosterStatus: 'draft', reason: null, rowVersion: 1 };

/** `stored` is what the server holds; `put` answers a change (it may throw: the answer is lost). */
let stored: Roster;
let days: unknown[];
let readable: boolean;
let unitsFail = false;
let found: unknown[] = [];
function page(put: (body: Record<string, unknown>) => Response, permissions = ['hrm.rosters.read', 'hrm.rosters.update'], writable = true) {
  readable = true;
  serve((method, url, body) => {
    if (method === 'PUT') return put(body as Record<string, unknown>);
    if (/\/api\/hrm\/rosters\/r1$/.test(url)) { if (!readable) throw new TypeError('offline'); return json(stored); }
    if (url.includes('/roster-lines')) return json({ items: days, next: null });
    if (url.includes('/org-units')) return unitsFail ? problem('errors.data.unexpected', 500) : json(UNITS);
    if (url.includes('/checks')) return json({ messages: found });
    return json({ items: [], next: null });
  });
  show(<Routes><Route path="/time/rosters/*" element={<RostersScreen />} /></Routes>, shell(permissions, writable), '/time/rosters/r1');
}
const puts = () => sent.filter((c) => c.method === 'PUT').map((c) => c.body);
const lost = (): Response => { throw new TypeError('connection lost'); };
async function open(put: Parameters<typeof page>[0] = () => json({ rowVersion: 4 })) {
  page(put);
  await userEvent.click(await screen.findByRole('button', { name: 'Change the roster' }));
  return screen.findByRole('dialog');
}
async function name(dialog: HTMLElement, text: string) {
  const box = within(dialog).getByRole('textbox', { name: /Name/ });
  await userEvent.clear(box);
  await userEvent.type(box, text);
}
const press = (dialog: HTMLElement, label = 'Save') => userEvent.click(within(dialog).getByRole('button', { name: label }));

afterEach(() => { cleanup(); unitsFail = false; found = []; setWriteConfirmation(null); vi.unstubAllGlobals(); });

describe('FR-HRM-ATT-07 changing a draft roster', () => {
  it('sends only what changed with the version read, and closes', async () => {
    stored = ROSTER; days = [];
    const dialog = await open();
    await name(dialog, ' Early March ');
    await userEvent.click(within(dialog).getByRole('button', { name: /Unit/ }));
    await userEvent.click(await screen.findByRole('option', { name: /The whole company/ }));
    await press(dialog);
    await vi.waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(puts()).toEqual([{ name: 'Early March', wholeCompany: true, rowVersion: 3 }]);
  });

  it('sends nothing when nothing changed, and asks for a name', async () => {
    stored = ROSTER; days = [];
    let dialog = await open();
    await userEvent.clear(within(dialog).getByRole('textbox', { name: /Name/ }));
    await press(dialog);
    expect(await within(dialog).findByText('Give the roster a name.')).toBeTruthy();
    cleanup();
    dialog = await open();
    await press(dialog);
    await vi.waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(puts()).toEqual([]);
  });

  it('keeps a date that is typed only halfway on the page and does not save it', async () => {
    stored = ROSTER; days = [];
    const dialog = await open();
    const first = within(dialog).getByRole('group', { name: /First day/ });
    await userEvent.click(within(first).getByRole('spinbutton', { name: /^year/ }));
    await userEvent.keyboard('20'); // on the way to 2026
    await name(dialog, 'April');
    await press(dialog);
    expect(await within(dialog).findByText('Fill in this field completely.')).toBeTruthy();
    expect(within(dialog).getByRole('group', { name: /First day/ })).toBeTruthy();
    expect(puts()).toEqual([]);
  });

  it('offers it for a draft only, disabled while the licence allows reading only, and not without the right', async () => {
    stored = ROSTER; days = [];
    page(lost, undefined, false);
    expect(((await screen.findByRole('button', { name: 'Change the roster' })) as HTMLButtonElement).disabled).toBe(true);
    cleanup();
    page(lost, ['hrm.rosters.read']);
    await screen.findByRole('heading', { name: 'March' });
    expect(screen.queryByRole('button', { name: 'Change the roster' })).toBeNull();
    cleanup();
    stored = { ...ROSTER, status: 'published' };
    page(lost);
    await screen.findByRole('heading', { name: 'March' });
    expect(screen.queryByRole('button', { name: 'Change the roster' })).toBeNull();
  });

  it('with days only the name can change', async () => {
    stored = ROSTER; days = [LINE];
    const dialog = await open();
    expect(within(dialog).getByText(/cannot change any more/)).toBeTruthy();
    expect((within(dialog).getByRole('button', { name: /Unit/ }) as HTMLButtonElement).disabled).toBe(true);
    await name(dialog, 'First week');
    await press(dialog);
    await vi.waitFor(() => expect(puts()).toEqual([{ name: 'First week', rowVersion: 3 }]));
  });
});

describe('FR-HRM-ATT-07 what the server answers', () => {
  it('says a refusal at its field, one without a text too, and keeps what was typed', async () => {
    stored = ROSTER; days = [];
    let dialog = await open(() => problem('errors.data.validation', 400, { orgUnitId: ['errors.hrm.roster.has_days'] }));
    await name(dialog, 'Kept');
    await press(dialog);
    expect((await within(dialog).findAllByText(/this roster already has days/)).length).toBeGreaterThan(0);
    expect((within(dialog).getByRole('textbox', { name: /Name/ }) as HTMLInputElement).value).toBe('Kept');
    cleanup();
    dialog = await open(() => problem('errors.hrm.roster.brand_new_rule', 400));
    await name(dialog, 'Kept');
    await press(dialog);
    const alert = await within(dialog).findByRole('alert');
    expect(alert.textContent).toContain('The server refused this change (errors.hrm.roster.brand_new_rule)');
    expect(alert.textContent).not.toMatch(/not known/);
  });

  it('a lost answer whose change is there counts as saved, and nothing is sent twice', async () => {
    stored = ROSTER; days = [];
    const dialog = await open((body) => { stored = { ...ROSTER, name: String(body.name), rowVersion: 4 }; return lost(); });
    await name(dialog, 'April');
    await press(dialog);
    await vi.waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(await screen.findByText('The roster is changed.')).toBeTruthy();
    expect(puts()).toHaveLength(1);
  });

  it('a lost answer that cannot be checked is "not known"; the next press only reads, and saves again after that', async () => {
    stored = ROSTER; days = [];
    let answer: () => Response = () => { readable = false; return lost(); };
    const dialog = await open(() => answer());
    await name(dialog, 'April');
    await press(dialog);
    expect(await within(dialog).findByText(/it is not known whether the change was saved/)).toBeTruthy();
    await press(dialog, 'Read the roster again'); // still offline
    expect(puts()).toHaveLength(1);
    expect(await within(dialog).findByText(/it is not known/)).toBeTruthy();
    readable = true;
    await press(dialog, 'Read the roster again');
    expect(await within(dialog).findByText(/was not saved/)).toBeTruthy();
    expect(puts()).toHaveLength(1);
    expect((within(dialog).getByRole('textbox', { name: /Name/ }) as HTMLInputElement).value).toBe('April');
    answer = () => json({ rowVersion: 4 });
    await press(dialog);
    await vi.waitFor(() => expect(puts()).toEqual([{ name: 'April', rowVersion: 3 }, { name: 'April', rowVersion: 3 }]));
  });

  it("after somebody else's change it takes their other fields and can be saved", async () => {
    stored = ROSTER; days = [];
    const dialog = await open((body) => {
      if (body.rowVersion === 3) { stored = { ...ROSTER, orgUnitId: 'u2', periodEnd: '2026-03-15', rowVersion: 7 }; return problem('errors.data.concurrency_conflict', 409); }
      return json({ rowVersion: 8 });
    });
    await name(dialog, 'April');
    await press(dialog);
    expect(await within(dialog).findByText(/Somebody else changed this roster meanwhile/)).toBeTruthy();
    expect(within(dialog).getByRole('button', { name: /Unit/ }).textContent).toContain('Laboratory');
    await press(dialog);
    await vi.waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(puts()[1]).toEqual({ name: 'April', rowVersion: 7 });
  });

  it('published meanwhile: says so and saves no more', async () => {
    stored = ROSTER; days = [];
    const dialog = await open(() => { stored = { ...ROSTER, status: 'published', rowVersion: 4 }; return problem('errors.data.concurrency_conflict', 409); }); // publishing raises the version, and the server looks at the version first (R-3163)
    await name(dialog, 'April');
    await press(dialog);
    expect(await within(dialog).findByText(/This roster is published/)).toBeTruthy();
    expect(within(dialog).queryByText(/Someone else changed|Somebody else changed/)).toBeNull();
    expect((within(dialog).getByRole('button', { name: 'Save' }) as HTMLButtonElement).disabled).toBe(true);
  });

  it('choosing not to change production is no lost answer', async () => {
    stored = ROSTER; days = [];
    const dialog = await open();
    setWriteConfirmation(() => Promise.resolve(false));
    await name(dialog, 'April');
    await press(dialog);
    expect(await within(dialog).findByText('Not saved: you chose not to change production.')).toBeTruthy();
    expect(puts()).toEqual([]);
  });

  it('stays open while its change is on its way', async () => {
    stored = ROSTER; days = [];
    let answer: (r: Response) => void = () => undefined;
    const dialog = await open(() => new Promise<Response>((resolve) => { answer = resolve; }) as unknown as Response);
    await name(dialog, 'April');
    await press(dialog);
    await vi.waitFor(() => expect(puts()).toHaveLength(1));
    await userEvent.keyboard('{Escape}');
    await press(dialog, 'Close');
    expect(screen.getByRole('dialog')).toBeTruthy();
    answer(json({ rowVersion: 4 }));
    await vi.waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(puts()).toHaveLength(1);
  });

  it('R-3164 a lost answer counts as saved when what was sent is there, whatever a colleague changed since, and the page shows the new roster', async () => {
    stored = ROSTER; days = [];
    const dialog = await open((body) => { stored = { ...ROSTER, name: String(body.name), periodEnd: '2026-03-07', rowVersion: 5 }; return lost(); });
    await name(dialog, 'April');
    await press(dialog);
    await vi.waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(await screen.findByText('The roster is changed.')).toBeTruthy();
    expect(await screen.findByRole('heading', { name: 'April' })).toBeTruthy();
    expect(puts()).toHaveLength(1);
  });

  it('R-3164 nothing left to send after a reading of its own: the page behind is read again and the person hears it is saved', async () => {
    stored = ROSTER; days = [];
    const dialog = await open(() => { stored = { ...ROSTER, name: 'Theirs', rowVersion: 4 }; return problem('errors.data.concurrency_conflict', 409); });
    await name(dialog, 'April');
    await press(dialog);
    expect(await within(dialog).findByText(/Somebody else changed this roster meanwhile/)).toBeTruthy();
    await name(dialog, 'Theirs');
    await press(dialog);
    await vi.waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(await screen.findByText('The roster is changed.')).toBeTruthy();
    expect(await screen.findByRole('heading', { name: 'Theirs' })).toBeTruthy();
    expect(puts()).toHaveLength(1);
  });

  it('R-3165 days that arrive while it is open lock unit and dates, and the new name can still be saved', async () => {
    stored = ROSTER; days = [];
    const dialog = await open((body) => {
      if (body.wholeCompany) { days = [LINE]; return problem('errors.data.validation', 400, { orgUnitId: ['errors.hrm.roster.has_days'] }); }
      return json({ rowVersion: 4 });
    });
    await name(dialog, 'April');
    await userEvent.click(within(dialog).getByRole('button', { name: /Unit/ }));
    await userEvent.click(await screen.findByRole('option', { name: /The whole company/ }));
    await press(dialog);
    expect((await within(dialog).findAllByText(/this roster already has days/)).length).toBeGreaterThan(0);
    const unit = within(dialog).getByRole('button', { name: /Unit/ }) as HTMLButtonElement;
    expect(unit.disabled).toBe(true);
    expect(unit.textContent).toContain('Operations');
    await press(dialog);
    await vi.waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(puts()).toEqual([{ name: 'April', wholeCompany: true, rowVersion: 3 }, { name: 'April', rowVersion: 3 }]);
  });

  it('R-3168 says when the units could not be loaded, and loads them on a press', async () => {
    stored = ROSTER; days = []; unitsFail = true;
    const dialog = await open();
    expect(await within(dialog).findByText(/the list is not complete/)).toBeTruthy();
    unitsFail = false;
    await userEvent.click(within(dialog).getByRole('button', { name: 'Try again' }));
    await vi.waitFor(() => expect(within(dialog).queryByText(/the list is not complete/)).toBeNull());
    expect(within(dialog).getByRole('button', { name: /Unit/ }).textContent).toContain('Operations');
  });

  it('R-3166 a day outside the roster is named and can be taken away', async () => {
    stored = ROSTER; days = [LINE];
    found = [{ code: 'outside_period', severity: 'error', employmentId: 'e1', date: '2026-03-12', detail: null }];
    page(() => { found = []; return json({ removed: 1 }); });
    expect(await screen.findByText(/A day outside the dates of the roster/)).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Take this day away' }));
    await vi.waitFor(() => expect(screen.queryByText(/A day outside the dates of the roster/)).toBeNull());
    expect(puts()).toEqual([{ changes: [{ employmentId: 'e1', workDate: '2026-03-12', remove: true }] }]);
  });

  describe('R-3170 taking a day away', () => {
    const DAY = { code: 'outside_period', severity: 'error', employmentId: 'e1', date: '2026-03-12', detail: null };
    const UNSURE = /it is not known whether this was done/;
    const take = async (put: Parameters<typeof page>[0]) => {
      stored = ROSTER; days = [LINE]; found = [DAY];
      page(put);
      await userEvent.click(await screen.findByRole('button', { name: 'Take this day away' }));
    };

    it('a lost answer is "not known", also when the day is gone and nothing is left to list', async () => {
      await take(() => { found = []; return lost(); });
      expect(await screen.findByText(UNSURE)).toBeTruthy();
      expect(await screen.findByText('No problems found.')).toBeTruthy();
      expect(screen.queryByText(/The server refused/)).toBeNull();
    });

    it('so is a broken answer of the server; the day stays listed and can be taken away again', async () => {
      let first = true;
      await take(() => { if (first) { first = false; return problem('errors.gateway', 502); } found = []; return json({ removed: 1 }); });
      expect(await screen.findByText(UNSURE)).toBeTruthy();
      await userEvent.click(await screen.findByRole('button', { name: 'Take this day away' }));
      expect(await screen.findByText('No problems found.')).toBeTruthy();
      expect(screen.queryByText(UNSURE)).toBeNull();
      expect(puts()).toHaveLength(2);
    });

    it('a refusal without a text stays a refusal with its code, and "no" at the production question sent nothing', async () => {
      await take(() => problem('errors.hrm.roster.brand_new_rule', 409));
      expect(await screen.findByText('The server refused this change (errors.hrm.roster.brand_new_rule). Nothing was changed.')).toBeTruthy();
      cleanup();
      setWriteConfirmation(() => Promise.resolve(false));
      await take(() => json({ removed: 1 }));
      expect(await screen.findByText('Not saved: you chose not to change production.')).toBeTruthy();
      expect(puts()).toHaveLength(0);
    });
  });
});
