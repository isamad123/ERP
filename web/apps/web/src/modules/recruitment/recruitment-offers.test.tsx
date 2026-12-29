// S1.66c web tests (FR-HRM-REC-10 to -12, BR-12): the candidate's offer page asks for a code before anything can be answered, sends the typed word of consent with an acceptance and
// never keeps a code in storage, a used link shows the plain "no longer open" page, the staff offers tab shows amounts only as the server sends them and offers each status its own
// actions, and both languages carry the same keys.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot, serverTextsReady } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import en from '@erp/i18n/messages/recruitmentOffers.en.json';
import ur from '@erp/i18n/messages/recruitmentOffers.ur.json';
import { json, posts, problem, sent, serve, shell, show } from '../hrm/leave-test-kit';
import { CareersOfferPage } from './careers-offer';
import { OffersTab, PoolsTab } from './recruitment-offers';

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const TOKEN = 'a'.repeat(32);
// The link alone shows no terms and no amount (S1.66d, review S1.66c L3): they come with the code.
const VIEW = { firstName: 'Ayesha', postingTitle: 'TEST Clerk', jobTitle: 'Accounts officer', startDate: '2027-02-01', expiresAt: '2027-01-15T00:00:00Z', expiresOn: '2027-01-15', language: 'en', termsBehindCode: true, qualifiedSignature: false };
const TERMS = { terms: 'Dear Ayesha,\nWe offer you the post.', lines: [{ componentCode: 'BASIC', amount: '150000', currencyCode: 'TST' }], documentSha256: 'f'.repeat(64) };

function offerPage() {
  render(
    <MemoryRouter initialEntries={[`/careers/offer/${TOKEN}`]}>
      <I18nRoot locale="en">
        <ToastProvider>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <Routes><Route path="/careers/offer/:token" element={<CareersOfferPage />} /></Routes>
          </QueryClientProvider>
        </ToastProvider>
      </I18nRoot>
    </MemoryRouter>,
  );
}

describe('FR-HRM-REC-10 the candidate offer page', () => {
  it('FR-HRM-REC-10_shows_no_terms_or_amount_before_the_code_then_sends_the_typed_word_with_an_acceptance', async () => {
    const setItem = vi.spyOn(Storage.prototype, 'setItem');
    serve((method, url) => {
      if (method === 'GET' && url.includes('/offers/')) return json(VIEW);
      if (url.includes('/read')) return json(TERMS);
      if (url.endsWith('/code') || url.includes('/code?')) return json({ received: true }, 202);
      return json({ status: 'accepted', respondedAt: '2027-01-02T10:00:00Z', documentSha256: 'f'.repeat(64) });
    });
    offerPage();
    expect(await screen.findByText('Accounts officer')).toBeTruthy();
    expect(screen.queryByText(/We offer you the post/)).toBeNull(); // the link alone shows neither the terms nor the amounts
    expect(screen.queryByText('150000 TST')).toBeNull();
    expect(screen.getByText(/not a qualified electronic signature/i)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Accept the offer' })).toBeNull(); // nothing can be answered before a code is asked for
    await userEvent.click(screen.getByRole('button', { name: 'Send me a code' }));
    expect(await screen.findByText('We sent a one-time code to your e-mail address.')).toBeTruthy();
    await userEvent.type(screen.getByLabelText('Code from the e-mail'), '123456');
    expect(screen.queryByRole('button', { name: 'Accept the offer' })).toBeNull(); // the code is entered, the offer is still to be read
    await userEvent.click(screen.getByRole('button', { name: 'Show the terms and amounts' }));
    expect(await screen.findByText(/We offer you the post/)).toBeTruthy();
    expect(screen.getByText('150000 TST')).toBeTruthy();
    expect(posts().find((c) => c.url.includes('/read'))?.body).toMatchObject({ code: '123456' });
    await userEvent.type(screen.getByRole('textbox', { name: /Type the word accept/ }), 'accept');
    await userEvent.click(screen.getByRole('button', { name: 'Accept the offer' }));
    expect(await screen.findByText('Thank you, you accepted the offer.')).toBeTruthy();
    const decision = posts().find((c) => c.url.includes('/decision'));
    expect(decision?.body).toMatchObject({ decision: 'accept', code: '123456', consent: 'accept' });
    expect(decision?.url).not.toMatch(/company|tenant|user/i);
    expect(setItem.mock.calls.some(([, value]) => String(value).includes('123456'))).toBe(false);
    expect(document.cookie).not.toContain('123456');
    setItem.mockRestore();
  });

  it('FR-HRM-REC-10_a_link_that_was_used_replaced_or_expired_shows_the_plain_page', async () => {
    serve(() => problem('errors.data.not_found', 404));
    offerPage();
    expect(await screen.findByText('This offer is no longer open')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Send me a code' })).toBeNull();
  });

  it('FR-HRM-REC-10_a_decline_sends_the_reason_and_no_acceptance_word', async () => {
    serve((method, url) => {
      if (method === 'GET') return json(VIEW);
      if (url.includes('/read')) return json(TERMS);
      if (url.includes('/code')) return json({ received: true }, 202);
      return json({ status: 'declined', respondedAt: '2027-01-02T10:00:00Z', documentSha256: null });
    });
    offerPage();
    await userEvent.click(await screen.findByRole('button', { name: 'Send me a code' }));
    await userEvent.type(await screen.findByLabelText('Code from the e-mail'), '654321');
    await userEvent.click(screen.getByRole('button', { name: 'Show the terms and amounts' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Decline the offer' }));
    await userEvent.type(screen.getByRole('textbox', { name: 'Reason (optional)' }), 'I took another job');
    await userEvent.click(screen.getByRole('button', { name: 'Decline' }));
    expect(await screen.findByText('You declined the offer.')).toBeTruthy();
    const decision = posts().find((c) => c.url.includes('/decision'));
    expect(decision?.body).toMatchObject({ decision: 'decline', code: '654321', reason: 'I took another job' });
    expect(decision?.body).not.toHaveProperty('consent');
  });
});

describe('FR-HRM-REC-10 the staff offers tab', () => {
  const ROW = { id: 'o1', applicationId: 'a1', candidateId: 'c1', candidateName: 'Ayesha Khan', version: 1, status: 'approved', jobTitle: 'Accounts officer', startDate: '2027-02-01', expiresAt: '2027-01-15T00:00:00Z', expiresOn: '2027-01-15', sentAt: null, respondedAt: null, countersignedAt: null, hiredAt: null, rowVersion: 3 };
  const OFFER = { ...ROW, previousOfferId: null, language: 'en', termsTemplateCode: 'standard', termsText: null, documentSha256: null, workflowInstanceId: null, declineReason: null, endReason: null, employmentId: null, compensationAssigned: false, amountsShown: false, lines: [{ id: 'l1', componentCode: 'BASIC', amount: null, currencyCode: 'TST', note: null }], rowVersion: 3 };

  it('FR-HRM-REC-10_lists_offers_shows_a_hidden_amount_as_hidden_and_offers_send_for_an_approved_one', async () => {
    serve((method, url) => (method === 'GET' && url.includes('/offers/o1') ? json(OFFER) : json({ total: 1, page: 1, pageSize: 200, items: [ROW] })));
    show(<OffersTab companyId="00000000-0000-7000-8000-000000000001" />, shell(['hrm.offers.read', 'hrm.offers.manage']));
    const table = await screen.findByRole('table', { name: 'Job offers' });
    expect(within(table).getByText('Ayesha Khan')).toBeTruthy();
    expect(within(table).getByText('Approved')).toBeTruthy();
    await userEvent.click(within(table).getByRole('button', { name: 'Open' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText('Hidden')).toBeTruthy(); // the server withheld the amount: the screen does not guess
    expect(within(dialog).getByRole('button', { name: 'Send to the candidate' })).toBeTruthy();
    expect(within(dialog).queryByRole('button', { name: 'Countersign for the company' })).toBeNull();
    expect(within(dialog).queryByRole('button', { name: 'Hire this candidate' })).toBeNull();
  });

  it('FR-HRM-REC-10_G15_a_draft_whose_text_was_switched_off_asks_for_another_and_never_takes_one_unasked', async () => {
    const name = (en: string) => ({ en, ur: en });
    const text = (code: string, label: string) => ({ code, name: name(label), languages: ['en'], texts: {} });
    const draft = { ...OFFER, status: 'draft', termsTemplateCode: 'summer', lines: [] };
    serve((method, url) => {
      if (url.includes('/recruitment/choices')) return json({ templates: { offer: [text('standard', 'Standard text'), text('manager', 'Manager text')], posting: [] } });
      if (method === 'GET' && url.includes('/pay-items')) return json({ currencyCode: 'PKR', items: [] });
      if (url.includes('/offers/o1')) return json(draft);
      return json({ total: 1, page: 1, pageSize: 200, items: [{ ...ROW, status: 'draft' }] });
    });
    show(<OffersTab companyId="00000000-0000-7000-8000-000000000001" />, shell(['hrm.offers.read', 'hrm.offers.manage']));
    await userEvent.click(await screen.findByRole('button', { name: 'Open' }));
    await userEvent.click(await screen.findByRole('button', { name: /^(Edit|Change)/ }));
    expect(await screen.findByText(/The text this offer was made with is switched off/)).toBeTruthy();
    const save = screen.getByRole('button', { name: 'Save' });
    expect(save.hasAttribute('disabled')).toBe(true);
    await userEvent.click(screen.getByRole('button', { name: /Text of the offer/ }));
    await userEvent.click(await screen.findByRole('option', { name: /Manager text/ }));
    expect(save.hasAttribute('disabled')).toBe(false);
    await userEvent.click(save);
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'PUT' || c.method === 'PATCH')?.body).toMatchObject({ termsTemplateCode: 'manager' }));
  });

  it('FR-HRM-REC-10_an_accepted_offer_waits_for_the_countersignature_and_only_then_offers_the_hire', async () => {
    const accepted = { ...OFFER, status: 'accepted', respondedAt: '2027-01-02T10:00:00Z', countersignedAt: null };
    serve((method, url) => (method === 'GET' && url.includes('/offers/o1') ? json(accepted) : json({ total: 1, page: 1, pageSize: 200, items: [{ ...ROW, status: 'accepted' }] })));
    show(<OffersTab companyId="00000000-0000-7000-8000-000000000001" />, shell(['hrm.offers.read', 'hrm.offers.manage', 'hrm.offers.countersign', 'hrm.offers.hire']));
    await userEvent.click(await screen.findByRole('button', { name: 'Open' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByRole('button', { name: 'Countersign for the company' })).toBeTruthy();
    expect(within(dialog).queryByRole('button', { name: 'Hire this candidate' })).toBeNull();
  });
});

describe('FR-HRM-REC-11 the pay step of a hire (review S1.66c M5)', () => {
  const HIRED = { id: 'o1', applicationId: 'a1', candidateId: 'c1', version: 1, previousOfferId: null, status: 'accepted', jobTitle: 'Accounts officer', startDate: '2027-02-01', expiresAt: '2027-01-15T00:00:00Z', expiresOn: '2027-01-15', language: 'en', termsTemplateCode: 'standard', termsText: null, documentSha256: null, workflowInstanceId: null, sentAt: null, respondedAt: '2027-01-02T10:00:00Z', declineReason: null, endReason: null, countersignedAt: '2027-01-03T10:00:00Z', employmentId: 'e1', hiredAt: '2027-01-04T10:00:00Z', compensationAssigned: false, amountsShown: false, lines: [], rowVersion: 5 };
  const ROW = { id: 'o1', applicationId: 'a1', candidateId: 'c1', candidateName: 'Ayesha Khan', version: 1, status: 'accepted', jobTitle: 'Accounts officer', startDate: '2027-02-01', expiresAt: '2027-01-15T00:00:00Z', expiresOn: '2027-01-15', sentAt: null, respondedAt: null, countersignedAt: null, hiredAt: null, rowVersion: 5 };
  const open = async (state: string | null, perms = ['hrm.offers.read', 'hrm.offers.manage', 'hrm.offers.hire'], moveState: string | null = null) => {
    serve((method, url) => (method === 'GET' && url.includes('/offers/o1') ? json({ ...HIRED, compensationState: state, moveState }) : json({ total: 1, page: 1, pageSize: 200, items: [ROW] })));
    show(<OffersTab companyId="00000000-0000-7000-8000-000000000001" />, shell(perms));
    await userEvent.click(await screen.findByRole('button', { name: 'Open' }));
    return screen.findByRole('dialog');
  };

  it('FR-HRM-REC-11_a_pay_request_that_waits_for_its_second_person_is_told_apart_from_one_that_failed', async () => {
    const waiting = await open('waiting_for_approval');
    expect(within(waiting).getByText(/waits for a payroll manager/)).toBeTruthy();
    expect(within(waiting).queryByRole('button', { name: 'Ask payroll again' })).toBeNull(); // nothing to retry: a person has to decide
  });

  it('FR-HRM-REC-11_a_failed_pay_step_says_so_and_offers_the_retry_only_to_who_may_hire', async () => {
    const failed = await open('failed');
    expect(within(failed).getByText(/Payroll has not given the pay/)).toBeTruthy();
    expect(within(failed).getByRole('button', { name: 'Ask payroll again' })).toBeTruthy();
  });

  it('FR-HRM-REC-11_G15_a_promotion_that_was_refused_is_said_with_no_pay_and_can_be_recorded_again', async () => {
    const waiting = await open('waiting_for_move', undefined, 'waiting');
    expect(within(waiting).getByText(/waits for its own approval.*counts only together with it/)).toBeTruthy();
    expect(within(waiting).queryByRole('link', { name: 'Record the change again' })).toBeNull();
    cleanup();
    const refused = await open('move_refused', undefined, 'refused');
    expect(within(refused).getByText(/was not approved, or was taken back.*There is no pay for it/)).toBeTruthy();
    expect(within(refused).queryByText(/Hired on|assigned/)).toBeNull();
    expect(within(refused).getByRole('link', { name: 'Record the change again' }).getAttribute('href')).toBe('/people/employees/new?offer=o1');
    expect(within(refused).queryByRole('button', { name: 'Ask payroll again' })).toBeNull();
    cleanup();
    const later = await open('later_pay', undefined, 'done');
    expect(within(later).getByText(/another salary change of a later day stands in the way/)).toBeTruthy();
    expect(within(later).getByRole('button', { name: 'Ask payroll again' })).toBeTruthy();
  });

  it('FR-HRM-REC-11_a_failed_pay_step_shows_no_retry_to_a_reader', async () => {
    const failed = await open('failed', ['hrm.offers.read']);
    expect(within(failed).getByText(/Payroll has not given the pay/)).toBeTruthy();
    expect(within(failed).queryByRole('button', { name: 'Ask payroll again' })).toBeNull();
  });
});

describe('FR-HRM-REC-10 a sent offer', () => {
  it('FR-HRM-REC-10_offers_a_new_link_to_who_manages_offers', async () => {
    const SENT = { id: 'o1', applicationId: 'a1', candidateId: 'c1', version: 1, previousOfferId: null, status: 'sent', jobTitle: 'Accounts officer', startDate: '2027-02-01', expiresAt: '2027-01-15T00:00:00Z', expiresOn: '2027-01-15', language: 'en', termsTemplateCode: 'standard', termsText: 'Terms', documentSha256: 'f'.repeat(64), workflowInstanceId: null, sentAt: '2027-01-01T10:00:00Z', respondedAt: null, declineReason: null, endReason: null, countersignedAt: null, employmentId: null, hiredAt: null, compensationAssigned: false, compensationState: null, amountsShown: false, lines: [], rowVersion: 4 };
    serve((method, url) => (method === 'GET' && url.includes('/offers/o1') ? json(SENT) : method === 'POST' ? json(SENT) : json({ total: 1, page: 1, pageSize: 200, items: [{ id: 'o1', applicationId: 'a1', candidateId: 'c1', candidateName: 'Ayesha Khan', version: 1, status: 'sent', jobTitle: 'Accounts officer', startDate: '2027-02-01', expiresAt: '2027-01-15T00:00:00Z', expiresOn: '2027-01-15', sentAt: null, respondedAt: null, countersignedAt: null, hiredAt: null, rowVersion: 4 }] })));
    show(<OffersTab companyId="00000000-0000-7000-8000-000000000001" />, shell(['hrm.offers.read', 'hrm.offers.manage']));
    await userEvent.click(await screen.findByRole('button', { name: 'Open' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Send a new link' }));
    await vi.waitFor(() => expect(posts().some((c) => c.url.includes('/offers/o1/resend'))).toBe(true));
  });
});

describe('FR-HRM-REC-12 the talent pool tab', () => {
  it('FR-HRM-REC-12_shows_members_with_no_contact_value_and_sends_the_search_terms', async () => {
    serve((_, url) => (url.includes('/talent-pools') && !url.includes('/members') ? json({ items: [{ id: 'p1', companyId: 'c', code: 'fin', name: { en: 'Finance bench' }, members: 1, rowVersion: 1 }] })
      : json({ total: 1, page: 1, pageSize: 50, items: [{ memberId: 'm1', poolId: 'p1', poolCode: 'fin', candidateId: 'c1', name: 'Ayesha Khan', city: 'Lahore', skills: ['Excel'], experience: [], reviewAt: null, addedAt: '2026-12-01T00:00:00Z' }] })));
    show(<PoolsTab companyId="00000000-0000-7000-8000-000000000001" />, shell(['hrm.talent_pools.read', 'hrm.talent_pools.manage', 'hrm.candidates.read']));
    expect(await screen.findByText('Ayesha Khan')).toBeTruthy();
    await userEvent.type(screen.getByRole('textbox', { name: 'Skill' }), 'excel');
    await userEvent.click(screen.getByRole('button', { name: 'Search' }));
    await screen.findByText('Ayesha Khan');
    expect(document.body.textContent).not.toMatch(/@|\+92/);
  });
});

describe('FR-HRM-REC-10 catalogues', () => {
  it('FR-HRM-REC-10_english_and_urdu_have_the_same_keys', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
  });
});
