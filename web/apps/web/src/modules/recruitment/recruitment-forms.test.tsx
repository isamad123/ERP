// G15 step 2 web tests (CR-245, B48 to B51, B121, B125, B127, B128; FR-HRM-REC-01 to -04, -10): no code and no HTML is typed anywhere, what nobody changed is not sent, and the careers page shows the
// company's words as text.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot, serverTextsReady } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import { COMPANY, json, sent, serve, shell, show } from '../hrm/leave-test-kit';
import type { Posting, Requisition } from '../../api/recruitment';
import { CareersListPage } from './careers';
import { OffersTab } from './recruitment-offers';
import { NewPosting, Questions, isWhole, toDraft, toQuestion, type QuestionDraft } from './recruitment-posting';
import { ProfileLines } from './recruitment-profile';
import { ChangeRequisition, NewRequisition } from './recruitment-request';
import TextTemplates from './recruitment-templates';
import { htmlToText, textToHtml } from './recruitment-text';

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const CHOICES = {
  employmentTypes: [{ code: 'permanent', name: { en: 'Permanent', ur: 'مستقل' } }, { code: 'contract', name: { en: 'Contract' } }],
  templates: {
    posting: [{ code: 'standard', name: { en: 'Standard posting' }, languages: ['en', 'ur'] }, { code: 'shop', name: { en: 'Shop staff' }, languages: ['en'] }],
    offer: [{ code: 'standard', name: { en: 'Standard offer' }, languages: ['en', 'ur'] }, { code: 'urdu', name: { en: 'Offer in Urdu' }, languages: ['ur'] }],
  },
};
const pick = async (scope: HTMLElement, field: RegExp, option: string | RegExp) => {
  await userEvent.click(await within(scope).findByRole('button', { name: field }));
  await userEvent.click(await screen.findByRole('option', { name: option }));
};

describe('FR-HRM-REC-02 the text of an advert', () => {
  it('G15_turns_typed_lines_into_the_simple_formatting_and_escapes_everything_else', () => {
    expect(textToHtml('# The work\nServe **people** and *smile*\nEvery day\n\n- Till\n- Shelves\n\n1. Apply\n2. Wait\n\nSee [our site](https://example.test/a)')).toBe(
      '<h3>The work</h3><p>Serve <strong>people</strong> and <em>smile</em><br>Every day</p><ul><li>Till</li><li>Shelves</li></ul><ol><li>Apply</li><li>Wait</li></ol><p>See <a href="https://example.test/a">our site</a></p>');
    expect(textToHtml('<script>x()</script> 5 < 6 & [bad](javascript:x)')).toBe('<p>&lt;script&gt;x()&lt;/script&gt; 5 &lt; 6 &amp; [bad](javascript:x)</p>');
    expect(textToHtml('C# and \\*not bold\\* 2 * 3 * 4')).toBe('<p>C# and *not bold* 2 * 3 * 4</p>');
  });

  it('G15_reads_a_kept_advert_back_into_the_same_lines', () => {
    const html = '<h3>About the role</h3><p>A <strong>good</strong> <u>job</u>, 3*4 &amp; more<br>- not a list</p><h4>Pay</h4><ul><li>Fair &lt;b&gt;</li><li><em>Weekly</em></li></ul><ol><li>One</li></ol><p><a href="mailto:hr@example.test">Write</a></p>';
    expect(textToHtml(htmlToText(html))).toBe(html);
  });
});

describe('FR-HRM-REC-01 a hiring request', () => {
  const lists = (method: string, url: string) => {
    if (url.includes('/choices')) return json(CHOICES);
    if (url.includes('/org-units')) return json({ items: [{ id: 'u1', code: 'U1', nameI18n: { en: 'Shops' } }] });
    if (url.includes('/hrm/grades')) return json({ items: [{ id: 'g1', code: 'G1', nameI18n: { en: 'Grade one' }, isActive: true }, { id: 'g2', code: 'G2', nameI18n: { en: 'Old grade' }, isActive: false }] });
    if (url.includes('/org/locations')) return json({ items: [{ id: 'l1', code: 'L1', nameI18n: { en: 'Lahore' } }] });
    if (url.includes('/holders')) return json({ position: { id: 'p1' }, vacantFte: 1, holders: [] });
    if (url.includes('/positions')) return json({ items: [{ id: 'p1', positionCode: 'P-1', title: 'Cashier', status: 'open' }] });
    return method === 'GET' ? json({ items: [] }) : json({ id: 'r9' }, 201);
  };

  it('G15_is_written_with_grade_place_kind_of_job_chosen_by_name', async () => {
    serve(lists);
    show(<NewRequisition companyId={COMPANY} onCreated={() => undefined} />, shell(['hrm.requisitions.manage', 'hrm.grades.read', 'org.locations.read', 'hrm.positions.read']));
    await userEvent.click(screen.getByRole('button', { name: 'New hiring request' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).queryByRole('combobox', { name: /Hiring manager/ })).toBeTruthy(); // its search asks the recruitment list of colleagues, not the employee list (G1, line A24)
    await pick(dialog, /Unit/, /Shops/);
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Job title/ }), 'Cashier');
    await userEvent.click(await within(dialog).findByRole('button', { name: /Grade/ }));
    expect(screen.queryByRole('option', { name: /Old grade/ })).toBeNull();
    await userEvent.click(await screen.findByRole('option', { name: /Grade one/ }));
    await pick(dialog, /Place of work/, /Lahore/);
    await pick(dialog, /Kind of job/, 'Permanent');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'POST')?.body).toEqual({ companyId: COMPANY, orgUnitId: 'u1', jobTitle: 'Cashier', headcount: 1, justification: null, gradeId: 'g1', locationId: 'l1', employmentType: 'permanent' }));
  });

  it('G15_for_a_position_takes_its_unit_and_a_change_clears_what_was_emptied', async () => {
    const row = { id: 'r1', companyId: COMPANY, orgUnitId: 'u0', gradeId: 'g1', locationId: null, positionId: null, neededBy: null, employmentType: 'permanent', jobTitle: 'Clerk', headcount: 1, justification: 'Two left', rowVersion: 3, status: 'draft' } as unknown as Requisition;
    serve(lists);
    show(<ChangeRequisition row={row} />, shell(['hrm.requisitions.manage', 'hrm.grades.read', 'org.locations.read', 'hrm.positions.read']));
    await userEvent.click(screen.getByRole('button', { name: 'Change the request' }));
    const dialog = await screen.findByRole('dialog');
    await pick(dialog, /Position/, /Cashier/);
    await vi.waitFor(() => expect(within(dialog).queryByRole('button', { name: /^Unit/ })).toBeNull());
    await pick(dialog, /Kind of job/, 'Not stated');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'PUT')?.body).toEqual({ jobTitle: 'Clerk', headcount: 1, justification: 'Two left', positionId: 'p1', clear: ['employmentType', 'gradeId'], rowVersion: 3 }));
  });
});

describe('FR-HRM-REC-02 a new posting', () => {
  it('B49_B121_is_made_from_a_template_by_name_with_the_companys_own_fields', async () => {
    const field = (more: object) => ({ fieldKey: 'shift', dataType: 'text', label: { en: 'Shift' }, help: null, validation: {}, defaultValue: null, isRequired: true, isUnique: false, section: null, seq: 1, retired: false, access: 'editable', options: [], ...more });
    serve((method, url) => (url.includes('/choices') ? json(CHOICES) : url.includes('/custom-fields/') ? json({ items: [field({})] }) : json({ id: 'p9' }, method === 'POST' ? 201 : 200)));
    const made = vi.fn();
    show(<NewPosting requisition={{ id: 'r1', companyId: COMPANY, jobTitle: 'Clerk' } as Requisition} onClose={() => undefined} onCreated={made} />, shell(['hrm.job_postings.manage']));
    const dialog = await screen.findByRole('dialog');
    await pick(dialog, /Start from/, 'Shop staff');
    await within(dialog).findByRole('textbox', { name: /Shift/ });
    await userEvent.click(within(dialog).getByRole('button', { name: 'Make the draft' }));
    expect(sent.some((c) => c.method === 'POST')).toBe(false); // a field the company asks for is empty
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Shift/ }), 'Night');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Make the draft' }));
    await vi.waitFor(() => expect(made).toHaveBeenCalled());
    expect(sent.find((c) => c.method === 'POST')?.body).toEqual({ requisitionId: 'r1', templateCode: 'shop', language: 'en', title: 'Clerk', custom: { shift: 'Night' } });
    // A template without a text in the language is not offered for it.
    await pick(dialog, /Language/, 'اردو');
    await userEvent.click(within(dialog).getByRole('button', { name: /Start from/ }));
    expect(screen.queryByRole('option', { name: 'Shop staff' })).toBeNull();
  });

  it('B125_the_answer_that_asks_for_a_look_is_chosen_never_typed_as_a_code', async () => {
    const posting = { questions: [{ id: 'q', sortOrder: 1, kind: 'choice', required: false, text: { en: 'Notice?' }, options: [{ code: 'now', label: { en: 'Now' } }, { code: 'month', label: { en: 'One month' } }], knockout: null }] } as unknown as Posting;
    let now: QuestionDraft[] = toDraft(posting);
    const change = vi.fn((qs: QuestionDraft[]) => { now = qs; });
    show(<Questions questions={now} isDisabled={false} onChange={change} />, shell([]));
    await userEvent.click(screen.getByRole('button', { name: /Review the application when the choice is/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'One month' }));
    expect(toQuestion(now[0]!)).toMatchObject({ options: posting.questions[0]!.options, knockout: { op: 'eq', value: 'month' } });
    const base = { kind: 'yes_no', required: true, en: 'Ok?', ur: '', options: [], flag: 'no' };
    expect(toQuestion(base).knockout).toEqual({ op: 'eq', value: false });
    expect(toQuestion({ ...base, kind: 'number', flag: '1,000' }).knockout).toEqual({ op: 'lt', value: 1000 });
    expect(isWhole({ ...base, kind: 'number', flag: '1,5' })).toBe(false);
    expect(isWhole({ ...base, kind: 'choice', flag: '', options: [{ code: 'a', label: { en: 'A' } }] })).toBe(false);
  });
});

describe('FR-HRM-REC-10 the texts and the offer', () => {
  it('B50_hr_changes_a_text_and_what_nobody_touched_goes_back_as_it_was', async () => {
    const template = { id: 't1', kind: 'posting', code: 'shop', name: { en: 'Shop staff', ur: 'عملہ' }, isActive: true, rowVersion: 6, textEn: '<p>Old</p>', textUr: '<ul><li>ایک<ul><li>دو</li></ul></li></ul>' };
    serve((method) => (method === 'GET' ? json({ items: [template], offerWords: ['candidate_name', 'lines'] }) : json(template)));
    show(<TextTemplates />, shell(['hrm.pipelines.manage']));
    await userEvent.click(await screen.findByRole('button', { name: /Change .*Shop staff/ }));
    const dialog = await screen.findByRole('dialog');
    const box = within(dialog).getByRole('textbox', { name: /Text in English/ });
    await userEvent.clear(box);
    await userEvent.type(box, '# New');
    await userEvent.click(within(dialog).getByRole('button', { name: 'See how it looks: Text in English' }));
    expect(await within(dialog).findByRole('heading', { name: 'New' })).toBeTruthy();
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'PUT')?.body).toEqual({ kind: 'posting', name: template.name, textEn: '<h3>New</h3>', textUr: template.textUr, isActive: true, rowVersion: 6 }));
  });

  it('B51_an_offer_names_language_text_and_pay_items_and_sends_the_amount_as_its_digits', async () => {
    serve((method, url) => {
      if (url.includes('/choices')) return json(CHOICES);
      if (url.includes('/pay-items')) return json({ currencyCode: 'PKR', items: [{ code: 'BASIC', name: { en: 'Basic salary' } }] });
      if (url.includes('/applications')) return json({ total: 1, items: [{ id: 'a1', status: 'active', postingTitle: 'Clerk', candidate: { id: 'c1', firstName: 'Sana', lastName: 'Iqbal' } }] });
      return url.includes('/offers/o1') ? json({ id: 'o1', status: 'draft', jobTitle: 'Clerk', version: 1, lines: [] }) : method === 'POST' ? json({ id: 'o1' }, 201) : json({ total: 0, items: [] });
    });
    show(<OffersTab companyId={COMPANY} />, shell(['hrm.offers.read', 'hrm.offers.manage']));
    await userEvent.click(await screen.findByRole('button', { name: 'New offer' }));
    const dialog = await screen.findByRole('dialog');
    await pick(dialog, /Application/, /Sana Iqbal/);
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Job title/ }), 'Clerk');
    for (const name of [/Start date/, /Open until/]) {
      const day = within(dialog).getByRole('group', { name });
      await userEvent.type(within(day).getByRole('spinbutton', { name: /day/i }), '5');
      await userEvent.type(within(day).getByRole('spinbutton', { name: /month/i }), '3');
      await userEvent.type(within(day).getByRole('spinbutton', { name: /year/i }), '2027');
    }

    await pick(dialog, /Language/, 'اردو');
    await pick(dialog, /Text of the offer/, 'Offer in Urdu');
    await pick(dialog, /Pay item/, 'Basic salary');
    const amount = await within(dialog).findByRole('textbox', { name: 'Amount (PKR)' });
    await userEvent.type(amount, '1,5');
    expect(within(dialog).getByRole('button', { name: 'Save' }).hasAttribute('disabled')).toBe(true);
    await userEvent.clear(amount);
    await userEvent.type(amount, '85,000.50');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'POST')?.body).toMatchObject({ language: 'ur', termsTemplateCode: 'urdu', lines: [{ componentCode: 'BASIC', amount: '85000.50', currencyCode: 'PKR' }] }));
  });
});

describe('FR-HRM-REC-03 the careers page and REC-04 the profile', () => {
  it('B128_shows_the_companys_words_as_text_and_the_jobs_under_headings', async () => {
    const job = (publicId: string, title: string, department: string | null) => ({ publicId, title, department, location: null, employmentType: 'Permanent', language: 'en', publishedAt: '2026-12-01T00:00:00Z', closesAt: null, closesOn: null, summary: '' });
    serve(() => json({ total: 3, page: 1, pageSize: 20, intro: 'We are <b>family</b>.\n\nJoin us.', groupBy: 'department', items: [job('1', 'Clerk', 'Finance'), job('2', 'Teller', 'Finance'), job('3', 'Guard', null)],
      filters: { locations: [], departments: [], employmentTypes: ['permanent'], employmentTypeNames: { permanent: 'Permanent' } } }));
    render(<MemoryRouter initialEntries={['/careers']}><I18nRoot locale="en"><ToastProvider><QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <Routes><Route path="/careers" element={<CareersListPage />} /></Routes></QueryClientProvider></ToastProvider></I18nRoot></MemoryRouter>);
    expect(await screen.findByText(/We are <b>family<\/b>/)).toBeTruthy();
    expect(screen.getAllByRole('heading', { level: 2 }).map((h) => h.textContent)).toEqual(['Finance', 'Other jobs']);
    expect(within(screen.getByRole('list', { name: 'Open jobs: Finance' })).getAllByRole('heading', { level: 3 }).map((h) => h.textContent)).toEqual(['Clerk', 'Teller']);
  });

  it('B127_shows_what_the_candidate_wrote_and_nothing_when_the_server_gave_nothing', () => {
    show(<ProfileLines profile={{ education: ['BSc Accounting'], skills: ['Excel', ' '] }} />, shell([]));
    expect(screen.getByRole('region', { name: 'Education' }).textContent).toContain('BSc Accounting');
    expect(within(screen.getByRole('region', { name: 'Skills' })).getAllByRole('listitem')).toHaveLength(1);
    expect(screen.queryByRole('region', { name: 'Experience' })).toBeNull();
  });
});
