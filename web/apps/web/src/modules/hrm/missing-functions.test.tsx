// HR functions that had no page (S1.99): a letter type and the letter of an event, what somebody is entitled to and holds, days worked out again, the versions of a file. Each: what is sent, what is refused before it is sent,
// what the page says when no clear answer comes, and who sees no button.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import Entitlements from './assets-entitlements';
import HeldAssets from './assets-held';
import type { AssetType } from '../../api/assets';
import { WorkOutAgain } from './attendance-days-again';
import LettersScreen from './letters';
import EventLetter from './letters-from-event';
import MyDocumentsScreen from './my-documents';
import { ProofList } from './proof-files';
import { COMPANY, json, problem, sent, serve, shell, show } from './leave-test-kit';

const cut = (): never => { throw new TypeError('cut'); };
/** The connection is back: the page reads again by itself. */
const back = () => { window.dispatchEvent(new Event('offline')); window.dispatchEvent(new Event('online')); };
const wrote = () => sent.filter((c) => c.method !== 'GET');
const button = (name: string | RegExp) => screen.getByRole('button', { name }) as HTMLButtonElement;
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const TYPE = { code: 'confirmation', label: { en: 'Confirmation letter' }, needsApproval: true, selfService: false, fields: [], eventKinds: ['confirmation'], containsSalary: false, salary: 'none', needsText: false, isActive: true, isSystem: true, itemId: 'i1', rowVersion: 2 };
const KINDS = { employeeTypes: [{ code: 'permanent', name: { en: 'Permanent' } }, { code: 'contract', name: { en: 'Contract' } }], kinds: [{ code: 'confirmation', name: { en: 'Confirmation' }, reasons: [] }, { code: 'promotion', name: { en: 'Promotion' }, reasons: [] }] };

describe('S1.99 FR-HRM-DOC-04 a letter type is added on the page', () => {
  it('refuses a bad or a used code before sending, names the template the type needs, and keeps the form when the answer is lost', async () => {
    let lose = true;
    serve((method, url) => {
      if (method === 'POST') { if (lose) cut(); return json({ items: [TYPE] }); }
      if (url.includes('letter-types')) return json({ items: [TYPE] });
      if (url.includes('employment-catalogue')) return json(KINDS);
      return json({ items: [], total: 0 });
    });
    show(<LettersScreen />, shell(['hrm.employee_letters.read', 'hrm.employee_letters.create', 'hrm.letter_types.manage']));
    await userEvent.click(await screen.findByRole('tab', { name: /[Tt]ypes/ }));
    await userEvent.click(await screen.findByRole('button', { name: 'Add a letter type' }));
    const dialog = await screen.findByRole('dialog');
    const add = () => within(dialog).getByRole('button', { name: 'Add a letter type' }) as HTMLButtonElement;
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Name in English/ }), 'Promotion letter');
    const code = within(dialog).getByRole('textbox', { name: /^Code/ });
    await userEvent.type(code, 'Promotion Letter');
    expect(within(dialog).getByText(/Use small letters a to z/)).toBeTruthy();
    await userEvent.clear(code);
    await userEvent.type(code, 'confirmation');
    expect(within(dialog).getByText('There is a letter type with this code already.')).toBeTruthy();
    expect(add().disabled).toBe(true);
    await userEvent.clear(code);
    await userEvent.type(code, 'promotion');
    expect(within(dialog).getByText(/document template with the code letter_promotion/)).toBeTruthy();
    await userEvent.click(await within(dialog).findByRole('checkbox', { name: 'Promotion' }));
    await userEvent.type(code, '{Enter}');
    expect(await within(dialog).findByText(/not known whether the letter type was added/)).toBeTruthy();
    lose = false;
    await userEvent.click(add());
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(wrote()[1]).toMatchObject({ method: 'POST', url: '/api/hrm/letter-types', body: { code: 'promotion', label: { en: 'Promotion letter' }, needsApproval: true, selfService: false, eventKinds: ['promotion'], isActive: true } });
  });

  it('R-3175 a type that was added although its answer was lost counts as added once the list can be read, and another one with this code does not', async () => {
    for (const mine of [true, false]) {
      let readable = true;
      let items = [TYPE];
      serve((method, url) => {
        if (method === 'POST') { readable = false; items = [TYPE, { ...TYPE, code: 'promotion', label: { en: mine ? 'Promotion letter' : 'Rise in rank' }, eventKinds: [], itemId: 'i2' }]; return cut(); }
        if (url.includes('letter-types')) return readable ? json({ items }) : cut();
        return json(url.includes('employment-catalogue') ? KINDS : { items: [], total: 0 });
      });
      show(<LettersScreen />, shell(['hrm.employee_letters.read', 'hrm.employee_letters.create', 'hrm.letter_types.manage']));
      await userEvent.click(await screen.findByRole('tab', { name: /[Tt]ypes/ }));
      await userEvent.click(await screen.findByRole('button', { name: 'Add a letter type' }));
      const dialog = await screen.findByRole('dialog');
      await userEvent.type(within(dialog).getByRole('textbox', { name: /Name in English/ }), 'Promotion letter');
      await userEvent.type(within(dialog).getByRole('textbox', { name: /^Code/ }), 'promotion{Enter}');
      expect(await within(dialog).findByText(/not known whether the letter type was added/)).toBeTruthy();
      readable = true;
      back();
      if (mine) { await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull()); expect(await screen.findByText(/The letter type is added/)).toBeTruthy(); } else expect(await within(dialog).findByText('There is a letter type with this code already.')).toBeTruthy();
      expect(wrote()).toHaveLength(1);
      cleanup();
    }
  });

  it('is not offered to somebody who holds the right for some companies only: a type belongs to all of them', async () => {
    serve((_, url) => (url.includes('letter-types') ? json({ items: [TYPE] }) : json({ items: [], total: 0 })));
    const rights = shell(['hrm.employee_letters.read', 'hrm.employee_letters.create', 'hrm.letter_types.manage']);
    show(<LettersScreen />, { ...rights, facts: { ...rights.facts, permissions: new Map([...rights.facts.permissions, ['hrm.letter_types.manage', [COMPANY]]]) } });
    await userEvent.click(await screen.findByRole('tab', { name: /[Tt]ypes/ }));
    expect(await screen.findByText('Confirmation letter')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Add a letter type' })).toBeNull();
  });

  it('is not offered without the right to manage letter types', async () => {
    serve((_, url) => (url.includes('letter-types') ? json({ items: [TYPE] }) : json({ items: [], total: 0 })));
    show(<LettersScreen />, shell(['hrm.employee_letters.read', 'hrm.employee_letters.create']));
    await waitFor(() => expect(sent.length).toBeGreaterThan(0));
    expect(screen.queryByRole('tab', { name: 'Letter types' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Add a letter type' })).toBeNull();
  });
});

describe('S1.99 FR-HRM-DOC-08 the letter of an event', () => {
  const event = { id: 'ev1', kind: 'confirmation', status: 'effective', replacedBy: null };
  const RIGHTS = ['hrm.employee_letters.read', 'hrm.employee_letters.create'];
  const letters = (items: unknown[], post: () => Response = () => json({}), types: unknown[] = [TYPE]) => serve((method, url) => (method === 'POST' ? post() : url.includes('letter-types') ? json({ items: types }) : json({ items, total: items.length })));
  const made = { id: 'l1', employmentId: 'e1', letterType: 'confirmation', typeLabel: TYPE.label, status: 'draft', sourceType: 'employment_event', sourceId: 'ev1', rowVersion: 1 };

  it('makes the draft in the language chosen, and shows the letter of the event instead of a second button', async () => {
    let list: unknown[] = [];
    serve((method, url) => { if (method === 'POST') { list = [made]; return json(made); } return url.includes('letter-types') ? json({ items: [TYPE] }) : json({ items: list, total: list.length }); });
    show(<EventLetter event={event} employmentId="e1" companyId={COMPANY} />, shell(RIGHTS));
    await userEvent.click(await screen.findByRole('button', { name: 'Make the letter: Confirmation letter' }));
    await userEvent.click(screen.getByRole('radio', { name: 'Urdu' }));
    await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: /draft/i }));
    await waitFor(() => expect(wrote()).toEqual([{ method: 'POST', url: '/api/hrm/letters/from-event/ev1', body: { language: 'ur' } }]));
    expect(await screen.findByText(/Letter of this event: Confirmation letter, Draft/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Make the letter/ })).toBeNull();
  });

  it('G9 R-3301 a letter that may stand without the salary is offered to HR too, and the page says that it was made without', async () => {
    letters([], () => json({ ...made, containsSalary: false }), [{ ...TYPE, containsSalary: true, salary: 'optional' }]);
    show(<EventLetter event={event} employmentId="e1" companyId={COMPANY} />, shell(RIGHTS));
    await userEvent.click(await screen.findByRole('button', { name: /Make the letter/ }));
    await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: /draft/i }));
    expect(await screen.findByText(/Confirmation letter: the draft was made without the salary/)).toBeTruthy();
  });

  it('tells a lost answer as not known, and a refusal in the server’s words', async () => {
    letters([], cut);
    show(<EventLetter event={event} employmentId="e1" companyId={COMPANY} />, shell(RIGHTS));
    await userEvent.click(await screen.findByRole('button', { name: /Make the letter/ }));
    await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: /draft/i }));
    expect(await screen.findByText(/not known whether the draft was made/)).toBeTruthy();
  });

  it('offers nothing for an event that does not stand, a kind without a letter, a letter with pay the person may not see, or without the right', async () => {
    const none = async (e: typeof event, rights: string[], types: unknown[] = [TYPE]) => {
      letters([], () => json({}), types);
      show(<EventLetter event={e} employmentId="e1" companyId={COMPANY} />, shell(rights));
      await new Promise((r) => { setTimeout(r, 30); });
      expect(screen.queryByRole('button')).toBeNull();
      cleanup();
    };
    await none({ ...event, status: 'cancelled' }, RIGHTS);
    await none({ ...event, kind: 'promotion' }, RIGHTS);
    await none(event, RIGHTS, [{ ...TYPE, containsSalary: true, salary: 'required' }]);
    await none(event, ['hrm.employee_letters.read']);
    expect(sent).toEqual([]); // without the right nothing is even asked
  });
});

describe('S1.99 FR-HRM-AST-04 AST-01 entitlements and what somebody holds', () => {
  const types = [{ id: 't1', companyId: COMPANY, code: 'uniform', name: { en: 'Uniform' }, kind: 'consumable', requiresAck: false, status: 'active' }, { id: 't2', companyId: COMPANY, code: 'laptop', name: { en: 'Laptop' }, kind: 'asset', requiresAck: true, status: 'active' }] as AssetType[];
  const row = { id: 'n1', assetTypeId: 't1', employeeType: 'permanent', quantity: 2, cycleMonths: 12, status: 'active', rowVersion: 3 };
  const page = (manage: boolean, put: () => Response = () => json({}), rows = () => [row, { ...row, id: 'n2', employeeType: 'contract', status: 'retired' }]) => {
    serve((method, url) => (method !== 'GET' ? put() : url.includes('employment-catalogue') ? json(KINDS) : json(rows())));
    show(<Entitlements company={COMPANY} manage={manage} types={types} />, shell(manage ? ['hrm.assets.manage'] : ['hrm.assets.issue']));
  };

  it('reads numbers strictly, refuses a second entitlement to the same item, and sends what was typed', async () => {
    page(true);
    expect((await screen.findByRole('row', { name: /Permanent/ })).textContent).toContain('Every 12 months');
    expect(screen.queryByRole('row', { name: /Contract/ })).toBeNull(); // taken back
    await userEvent.click(button('Add an entitlement'));
    const dialog = screen.getByRole('dialog');
    const pickKind = async (name: string) => { await userEvent.click(within(dialog).getByRole('button', { name: /Kind of employee/ })); await userEvent.click(await screen.findByRole('option', { name })); };
    await pickKind('Permanent');
    expect(within(dialog).getByText(/has an entitlement to this item already/)).toBeTruthy();
    await pickKind('Contract');
    const many = within(dialog).getByRole('textbox', { name: /How many/ });
    const months = within(dialog).getByRole('textbox', { name: /Every how many months/ });
    const save = within(dialog).getByRole('button', { name: 'Save' }) as HTMLButtonElement;
    await userEvent.type(many, '1.5');
    expect(within(dialog).getByText('Give a whole number of at least 1.')).toBeTruthy();
    await userEvent.type(months, '121');
    expect(within(dialog).getByText('Give a whole number from 1 to 120.')).toBeTruthy();
    expect(save.disabled).toBe(true);
    await userEvent.clear(many);
    await userEvent.type(many, '3');
    await userEvent.clear(months);
    expect(save.disabled).toBe(true); // emptied is not the old value
    await userEvent.type(months, '6{Enter}');
    await waitFor(() => expect(wrote()).toEqual([{ method: 'PUT', url: '/api/hrm/assets/entitlements', body: { companyId: COMPANY, assetTypeId: 't1', employeeType: 'contract', quantity: 3, cycleMonths: 6, rowVersion: 0 } }]));
  });

  it('one that somebody else changed meanwhile is not overwritten unseen: what stands there now is shown, and a second press saves', async () => {
    let now = row;
    let answers = [new Response(JSON.stringify({ title: 'errors.data.concurrency', status: 409 }), { status: 409, headers: { 'Content-Type': 'application/problem+json' } })];
    page(true, () => { now = { ...row, quantity: 5, cycleMonths: 6, rowVersion: 4 }; return answers.shift() ?? json({}); }, () => [now]);
    await userEvent.click(await screen.findByRole('button', { name: 'Change: Permanent, Uniform' }));
    const dialog = screen.getByRole('dialog');
    const many = within(dialog).getByRole('textbox', { name: /How many/ }) as HTMLInputElement;
    await userEvent.clear(many);
    await userEvent.type(many, '9{Enter}');
    expect(await within(dialog).findByText(/It now says: 5, every 6 months/)).toBeTruthy();
    expect(many.value).toBe('9');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(wrote().map((c) => [(c.body as { rowVersion: number }).rowVersion, (c.body as { quantity: number }).quantity])).toEqual([[3, 9], [4, 9]]);

    answers = [new Response(JSON.stringify({ title: 'errors.data.concurrency', status: 409 }), { status: 409, headers: { 'Content-Type': 'application/problem+json' } })];
    await userEvent.click(await screen.findByRole('button', { name: 'End: Permanent, Uniform' }));
    await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'End' }));
    expect(await screen.findByText(/^This entitlement was changed meanwhile, so it was not ended\. Look at it again first\.$/)).toBeTruthy();
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  describe('R-3131 the answer to one’s own change is lost although it was saved', () => {
    const conflict = () => new Response(JSON.stringify({ title: 'errors.data.concurrency', status: 409 }), { status: 409, headers: { 'Content-Type': 'application/problem+json' } });
    const type = async (name: RegExp, text: string) => { const box = within(screen.getByRole('dialog')).getByRole('textbox', { name }); await userEvent.clear(box); await userEvent.type(box, text); };
    const save = () => userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Save' }));
    const gone = () => waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());

    it('a change that stands there when the list is read again counts as saved, and nothing is sent twice', async () => {
      let now = row;
      page(true, () => { now = { ...row, quantity: 7, rowVersion: 4 }; return cut(); }, () => [now]);
      await userEvent.click(await screen.findByRole('button', { name: 'Change: Permanent, Uniform' }));
      await type(/How many/, '7');
      await save();
      await gone();
      expect(await screen.findByText('The entitlement is saved.')).toBeTruthy();
      expect(wrote()).toHaveLength(1);
    });

    it('a new one too: it is not told that there is one already', async () => {
      let all = [row];
      page(true, () => { all = [row, { ...row, id: 'n9', employeeType: 'contract', quantity: 3, cycleMonths: 6, rowVersion: 1 }]; return cut(); }, () => all);
      await screen.findByRole('row', { name: /Permanent/ });
      await userEvent.click(button('Add an entitlement'));
      await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: /Kind of employee/ }));
      await userEvent.click(await screen.findByRole('option', { name: 'Contract' }));
      await type(/How many/, '3');
      await type(/Every how many months/, '6');
      await save();
      await gone();
      expect(await screen.findByText('The entitlement is saved.')).toBeTruthy();
    });

    it('R-3175 a new one, with a list that can only be read later: it counts as saved then, not as "has one already", but not while something else is typed', async () => {
      const made = { ...row, id: 'n9', employeeType: 'contract', quantity: 3, cycleMonths: 6, rowVersion: 1 };
      for (const typed of ['3', '4']) {
        let all = [row];
        let readable = true;
        page(true, () => { all = [row, made]; readable = false; return cut(); }, () => (readable ? all : cut()));
        await screen.findByRole('row', { name: /Permanent/ });
        await userEvent.click(button('Add an entitlement'));
        await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: /Kind of employee/ }));
        await userEvent.click(await screen.findByRole('option', { name: 'Contract' }));
        await type(/How many/, '3');
        await type(/Every how many months/, '6');
        await save();
        expect(await within(screen.getByRole('dialog')).findByText(/not known whether this was saved/)).toBeTruthy();
        if (typed !== '3') await type(/How many/, typed);
        readable = true;
        back();
        if (typed === '3') { await gone(); expect(await screen.findByText('The entitlement is saved.')).toBeTruthy(); } else {
          expect(await within(screen.getByRole('dialog')).findByText(/has an entitlement to this item already/)).toBeTruthy();
          await type(/How many/, '3'); // typing alone never closes the form
          expect(screen.getByRole('dialog')).toBeTruthy();
        }
        expect(wrote()).toHaveLength(1);
        cleanup();
      }
    });

    it('while the list cannot be read it is "not known"; the next press finds it saved, and something else typed since is not said to be somebody else’s doing', async () => {
      let now = row;
      let readable = true;
      let lose = true;
      const open = () => page(true, () => { if (lose) { lose = false; readable = false; now = { ...row, quantity: 7, rowVersion: 4 }; return cut(); } readable = true; return conflict(); }, () => (readable ? [now] : cut()));
      const start = async () => { open(); await userEvent.click(await screen.findByRole('button', { name: 'Change: Permanent, Uniform' })); await type(/How many/, '7'); await save(); expect(await within(screen.getByRole('dialog')).findByText(/not known whether this was saved/)).toBeTruthy(); };
      await start();
      await save();
      await gone();
      expect(await screen.findByText('The entitlement is saved.')).toBeTruthy();
      cleanup();
      now = row; lose = true;
      await start();
      await type(/How many/, '8');
      await save();
      expect(await within(screen.getByRole('dialog')).findByText(/what you see below is not saved yet\. It now says: 7, every 12 months/)).toBeTruthy();
      expect(screen.queryByText(/[Ss]omebody else/)).toBeNull();
    });
  });

  it('takes one back after a question, and tells a lost answer as not known', async () => {
    let lose = true;
    page(true, () => { if (lose) { lose = false; cut(); } return json({}); });
    await userEvent.click(await screen.findByRole('button', { name: 'End: Permanent, Uniform' }));
    const dialog = screen.getByRole('dialog');
    expect(within(dialog).getByText(/Permanent are no longer due Uniform/)).toBeTruthy();
    await userEvent.click(within(dialog).getByRole('button', { name: 'End' }));
    expect(await within(dialog).findByText(/not known/)).toBeTruthy();
    await userEvent.click(within(dialog).getByRole('button', { name: 'End' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(wrote()[0]?.body).toMatchObject({ ended: true, assetTypeId: 't1', employeeType: 'permanent', rowVersion: 3 });
  });

  it('shows no button to somebody who only hands things out', async () => {
    page(false);
    await screen.findByRole('row', { name: /Permanent/ });
    expect(screen.queryByRole('button', { name: /entitlement|End|Change/ })).toBeNull();
  });

  it('lists what an employee holds first and what came back after', async () => {
    const held = (o: Record<string, unknown>) => ({ id: 'h1', assetId: 'a1', tag: 'LT-7', typeCode: 'laptop', typeName: { en: 'Laptop' }, issuedOn: '2026-12-01', expectedReturnOn: null, returnedOn: null, status: 'issued', acknowledgedAt: null, returnRequestedAt: null, ...o });
    serve(() => json([held({ id: 'h2', assetId: 'a2', tag: 'LT-1', status: 'returned', returnedOn: '2026-12-10' }), held({})]));
    show(<HeldAssets employmentId="e1" />, shell(['hrm.assets.issue']));
    const table = await screen.findByRole('table');
    expect(within(table).getAllByRole('link').map((l) => l.textContent)).toEqual(['LT-7', 'LT-1']);
    expect(within(table).getAllByRole('link')[0]?.getAttribute('href')).toBe('/assets/a1');
    expect(screen.getByText('1 thing is with the employee now.')).toBeTruthy();
    expect(sent[0]?.url).toBe('/api/hrm/assets/employments/e1');
  });
});

describe('S1.99 FR-HRM-ATT-10 the days of one person are worked out again', () => {
  const RIGHT = ['hrm.attendance_days.process'];
  it('sends the range, says what became of the days, and a lost answer is told as not known', async () => {
    let lose = true;
    serve((method) => {
      if (method !== 'POST') return json({});
      if (lose) { lose = false; cut(); }
      return json({ days: [{ date: '2020-01-01', status: 'written', reason: null }, { date: '2020-01-02', status: 'unchanged', reason: null }, { date: '2020-01-03', status: 'skipped', reason: 'hrm.att.skip.no_policy' }, { date: '2020-01-04', status: 'skipped', reason: 'hrm.att.skip.never_heard' }] });
    });
    show(<WorkOutAgain employmentId="e1" from="2020-01-01" to="2020-01-31" />, shell(RIGHT));
    await userEvent.click(button('Work out again'));
    await userEvent.click(button('Work out'));
    expect(await screen.findByText(/not known whether the days were worked out again/)).toBeTruthy();
    await userEvent.click(button('Work out'));
    expect(await screen.findByText(/1 day has a new result\. 1 day came out the same\./)).toBeTruthy();
    expect(screen.getByText(/2 days were left as they are/)).toBeTruthy();
    expect(wrote().map((c) => [c.url, c.body])).toEqual(Array.from({ length: 2 }, () => ['/api/hrm/employments/e1/attendance-days/process', { from: '2020-01-01', to: '2020-01-31' }]));
  });

  it('refuses more days than the server takes, and is not shown without the right', () => {
    serve(() => json({}));
    show(<WorkOutAgain employmentId="e1" from="2020-01-01" to="2020-01-31" />, shell([]));
    expect(screen.queryByRole('button')).toBeNull();
    cleanup();
    show(<WorkOutAgain employmentId="e1" from="2020-01-01" to="2020-03-31" />, shell(RIGHT));
    return userEvent.click(button('Work out again')).then(() => {
      expect(screen.getByText('At most 62 days at a time.')).toBeTruthy();
      expect(button('Work out').disabled).toBe(true);
    });
  });
});

describe('S1.99 FR-KRN-DOC-01 the versions of a file', () => {
  const v = (n: number, o: Record<string, unknown> = {}) => ({ id: `f${n}`, fileName: `scan-${n}.pdf`, sizeBytes: 10, versionNo: n, status: 'clean', uploadedAt: '2026-12-01T05:00:00Z', isSensitive: true, ...o });
  const paper = (o: Record<string, unknown> = {}) => ({
    id: 'd1', employmentId: 'e1', employeeNo: 'E-1', employeeName: 'Ali Khan', documentType: 'national_id', typeLabel: { en: 'Identity card' }, category: 'identity', fieldClass: 'personal', status: 'rejected', title: null, issueDate: null, expiryDate: null,
    requestedDueDate: null, requestNote: null, rejectedReason: 'Blurred', fileId: 'f2', submittedAt: null, verifiedAt: null, overdue: false, expiresInDays: null, rowVersion: 4, ...o,
  });

  it('brings an earlier version of one’s own paper back after saying what that does, and the paper can then be handed in as it is', async () => {
    let versions = [v(2), v(1), v(0, { status: 'infected' })];
    serve((method, url) => {
      if (url.endsWith('/f1/restore')) { versions = [v(3, { fileName: 'scan-1.pdf' }), ...versions]; return json(versions[0]); }
      if (url.endsWith('/submit')) return json(paper({ status: 'submitted' }));
      if (method === 'GET' && url.includes('/versions')) return json(versions);
      if (url.includes('/api/doc/attachments')) return json([versions[0]]);
      if (url.includes('document-types')) return json({ items: [] });
      return json({ items: [paper()], total: 1 });
    });
    show(<MyDocumentsScreen />, shell(['hrm.employee_documents.read', 'hrm.employee_documents.update']));
    await userEvent.click(await screen.findByRole('button', { name: 'Versions of the file' }));
    const dialog = await screen.findByRole('dialog', {}, { timeout: 5000 });
    const items = await within(dialog).findAllByRole('listitem');
    expect(items).toHaveLength(3);
    expect(within(items[0] as HTMLElement).queryByRole('button', { name: /Bring back/ })).toBeNull(); // the newest already
    expect(within(items[2] as HTMLElement).queryAllByRole('button')).toHaveLength(0); // not clean: neither opened nor brought back
    await userEvent.click(within(dialog).getByRole('button', { name: 'Bring back version 1, scan-1.pdf' }));
    expect(within(dialog).getByText(/A copy of version 1 becomes the newest version.*handed in again/)).toBeTruthy();
    expect(wrote()).toEqual([]);
    await userEvent.click(within(dialog).getByRole('button', { name: 'Make it the newest' }));
    await waitFor(() => expect(wrote().map((c) => c.url)).toEqual(['/api/doc/attachments/f1/restore']));
    await waitFor(() => expect(within(dialog).getAllByRole('listitem')).toHaveLength(4));
    await userEvent.click(within(dialog).getAllByRole('button', { name: 'Close' })[0] as HTMLElement);
    await userEvent.click(button(/Replace|Hand in/));
    expect(await screen.findByText(/On file and not handed in yet: scan-1\.pdf/)).toBeTruthy();
    await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: /Send|Hand in/ }));
    await waitFor(() => expect(wrote().map((c) => c.url)).toEqual(['/api/doc/attachments/f1/restore', '/api/hrm/documents/d1/submit'])); // nothing uploaded a second time
  });

  it('a paper somebody changed meanwhile is read again and what was typed stays; the dialog does not close while the paper is on its way', async () => {
    let version = 4;
    let answer: ((r: Response) => void) | null = null;
    serve((_, url) => {
      if (url.includes('document-types')) return json({ items: [] });
      if (url.includes('/api/doc/attachments')) return json([v(3), v(2)]);
      return json({ items: [paper({ rowVersion: version })], total: 1 });
    });
    const plain = globalThis.fetch;
    vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {
      if (!url.endsWith('/submit')) return plain(url, init);
      sent.push({ method: 'POST', url, body: JSON.parse(String(init?.body)) });
      return new Promise<Response>((resolve) => { answer = resolve; });
    }));
    show(<MyDocumentsScreen />, shell(['hrm.employee_documents.read', 'hrm.employee_documents.update']));
    await userEvent.click(await screen.findByRole('button', { name: /Hand in a new file/ }));
    const dialog = screen.getByRole('dialog');
    const send = () => within(dialog).getByRole('button', { name: 'Hand in' }) as HTMLButtonElement;
    await waitFor(() => expect(send().disabled).toBe(false));
    await userEvent.type(within(dialog).getAllByRole('spinbutton')[0] as HTMLElement, '05');
    await userEvent.click(send());
    await waitFor(() => expect(answer).toBeTruthy());
    expect((within(dialog).getByRole('button', { name: 'Cancel' }) as HTMLButtonElement).disabled).toBe(true);
    await userEvent.keyboard('{Escape}');
    expect(screen.getByRole('dialog')).toBe(dialog);
    version = 5;
    const first = answer as unknown as (r: Response) => void;
    answer = null;
    first(problem('errors.data.concurrency', 409));
    await waitFor(() => expect((within(dialog).getByRole('button', { name: 'Cancel' }) as HTMLButtonElement).disabled).toBe(false));
    expect(within(dialog).getAllByRole('spinbutton')[0]?.textContent).toContain('5');
    await waitFor(async () => { if (!answer) await userEvent.click(send()); expect(answer).toBeTruthy(); });
    expect(wrote().map((c) => (c.body as { rowVersion: number }).rowVersion).at(-1)).toBe(5);
  });

  it('a hand-in whose answer was lost is told as not known, and the page behind reads again', async () => {
    let status = 'rejected';
    serve((_, url) => {
      if (url.includes('document-types')) return json({ items: [] });
      if (url.includes('/api/doc/attachments')) return json([v(3), v(2)]);
      return json({ items: [paper({ status })], total: 1 });
    });
    const plain = globalThis.fetch;
    vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {
      if (!url.endsWith('/submit')) return plain(url, init);
      status = 'submitted'; // it was done; only the answer is gone
      return Promise.reject(new TypeError('cut'));
    }));
    show(<MyDocumentsScreen />, shell(['hrm.employee_documents.read', 'hrm.employee_documents.update']));
    await userEvent.click(await screen.findByRole('button', { name: /Hand in a new file/ }));
    const dialog = screen.getByRole('dialog');
    await waitFor(() => expect((within(dialog).getByRole('button', { name: 'Hand in' }) as HTMLButtonElement).disabled).toBe(false));
    await userEvent.click(within(dialog).getByRole('button', { name: 'Hand in' }));
    expect(await within(dialog).findByText(/not known whether the paper was handed in/)).toBeTruthy();
    await userEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(screen.queryByRole('button', { name: /Hand in a new file/ })).toBeNull());
  });

  it('of a paper that was handed in, the versions are only read; a refusal is said in words', async () => {
    serve((_, url) => (url.includes('/versions') ? json([v(2), v(1)]) : url.includes('document-types') ? json({ items: [] }) : url.includes('/content') ? problem('errors.http.403', 403) : json({ items: [paper({ status: 'submitted' })], total: 1 })));
    show(<MyDocumentsScreen />, shell(['hrm.employee_documents.read', 'hrm.employee_documents.update']));
    await userEvent.click(await screen.findByRole('button', { name: 'Versions of the file' }));
    const dialog = await screen.findByRole('dialog', {}, { timeout: 5000 });
    expect(await within(dialog).findByText('Handed in')).toBeTruthy();
    expect(within(dialog).queryByRole('button', { name: /Bring back/ })).toBeNull();
    await userEvent.click(within(dialog).getByRole('button', { name: /Download version 1/ }));
    await waitFor(() => expect(dialog.querySelector('.erp-banner')).toBeTruthy());
  });

  it('a proof file offers its versions only when it has more than one', async () => {
    const files = [{ id: 'f2', fileName: 'proof.pdf', sizeBytes: 5, status: 'clean', versionNo: 2 }, { id: 'g1', fileName: 'other.pdf', sizeBytes: 5, status: 'clean', versionNo: 1 }];
    serve((_, url) => (url.includes('/versions') ? json([v(2), v(1)]) : json(files)));
    show(<ProofList owner="hrm.duty_requests" ownerId="r1" canDelete={false} />, shell([]));
    expect(await screen.findAllByRole('button', { name: /[Vv]ersions/ })).toHaveLength(1);
    await userEvent.click(button(/[Vv]ersions/));
    expect(await screen.findByRole('dialog', {}, { timeout: 5000 })).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Bring back/ })).toBeNull();
  });
});
