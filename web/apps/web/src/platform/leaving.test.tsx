// A customer who leaves, and a move, on the console (slice G19; FR-ADM-PLT-11, FR-KRN-TEN-10, FR-KRN-TEN-06), with answers of the server (tests/WebAnswers, R-3441).
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import APPROVED from '../../../../../tests/WebAnswers/leaving-approved.json';
import CERTIFICATE from '../../../../../tests/WebAnswers/leaving-certificate.json';
import CLOSED from '../../../../../tests/WebAnswers/leaving-closed.json';
import DELETED from '../../../../../tests/WebAnswers/leaving-deleted.json';
import MOVE from '../../../../../tests/WebAnswers/leaving-move.json';
import MOVES from '../../../../../tests/WebAnswers/leaving-moves.json';
import LeavingTab from './leaving';
import MoveTab from './leaving-move';
import LeavingRequest from './leaving-request';
import type { Leaving, RequestRow } from './api';
import './console-messages';
import './customers-messages';

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
const code = CLOSED.customer;
const open = { ...CLOSED, customerStatus: 'active', closing: null, unmet: ['errors.platform.offboarding.not_closed'] };
const settled = { ...CLOSED, unmet: [], filesHeld: 2, countedAt: '2026-12-29T08:00:00Z' };
const PROVISIONING = ['platform.tenants.lifecycle'];
const ADMIN = ['platform.tenants.delete'];

interface Sent { url: string; body: unknown }
const sent: Sent[] = [];
let certificate: unknown = CERTIFICATE;
function show(view: unknown, permissions: string[], write: () => Response | Promise<Response> = () => json(view), locale: 'en' | 'ur' = 'en', move = false) {
  sent.length = 0;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    if ((init?.method ?? 'GET') !== 'GET') { sent.push({ url, body: init?.body ? JSON.parse(String(init.body)) : null }); return write(); }
    if (url.endsWith('/certificate')) return json(certificate);
    if (url.endsWith('/moves')) return json(MOVES);
    if (url.endsWith('/clusters')) return json([{ name: 'pk-1', region: 'pk', status: 'active', databases: 3, maxDatabases: 50 }, { name: 'pk-2', region: 'pk', status: 'active', databases: 50, maxDatabases: 50 }]);
    return json(view);
  }));
  const can = (p: string) => permissions.includes(p);
  render(<I18nRoot locale={locale}><ToastProvider><MemoryRouter><QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
    {move ? <MoveTab code={code} status="active" can={can} /> : <LeavingTab code={code} can={can} />}</QueryClientProvider></MemoryRouter></ToastProvider></I18nRoot>);
}
afterEach(() => { cleanup(); vi.unstubAllGlobals(); certificate = CERTIFICATE; });
const button = (name: string) => screen.queryByRole('button', { name });
const pressed = async (name: string) => { await userEvent.click(await screen.findByRole('button', { name })); return screen.getByRole('dialog'); };

describe('FR-ADM-PLT-11 a customer who leaves', () => {
  it('R-3372: asks for the closing with a reason and a contact, once, and says that nothing is deleted', async () => {
    show(open, PROVISIONING, () => json(CLOSED, 201));
    const dialog = await pressed('Ask to close the customer');
    expect(within(dialog).getByText(/Nothing is deleted/)).toBeTruthy();
    expect(within(dialog).getByText(/First ask the customer: a full copy needs two people/)).toBeTruthy(); // R-3724
    const send = within(dialog).getByRole('button', { name: 'Send' });
    const type = async (label: RegExp, text: string) => userEvent.type(within(dialog).getByRole('textbox', { name: label }), text);
    await type(/^Reason/, 'Contract ended');
    await type(/^Contact at the customer/, 'Amina Shah');
    await userEvent.click(send);
    expect(sent).toEqual([]);
    await type(/^E-mail of the contact/, 'amina@customer.test');
    await userEvent.dblClick(send);
    await waitFor(() => expect(sent).toEqual([{ url: `/api/platform/customers/${code}/offboarding/close-request`, body: { reason: 'Contract ended', contactName: 'Amina Shah', contactEmail: 'amina@customer.test', agreedUntil: null, earlierCertificate: null } }]));
  });

  it('R-3378: a customer who came back with a backup is closed with the certificate file of the earlier deletion', async () => {
    show(open, PROVISIONING);
    const dialog = await pressed('Ask to close the customer');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Reason/ }), 'Restored machine');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Contact at the customer/ }), 'Amina Shah');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^E-mail of the contact/ }), 'amina@customer.test');
    await userEvent.click(within(dialog).getByRole('checkbox', { name: /deleted before/ }));
    await userEvent.click(within(dialog).getByRole('button', { name: 'Send' }));
    expect(sent).toEqual([]);
    await userEvent.upload(within(dialog).getByLabelText('Choose the certificate file', { selector: 'input' }), new File(['{"certificate":1}'], 'D-1.json', { type: 'application/json' }));
    await within(dialog).findByText('D-1.json');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Send' }));
    await waitFor(() => expect(sent[0]?.body).toMatchObject({ earlierCertificate: '{"certificate":1}' }));
  });

  it('R-3373 to R-3375: names in words everything that still stands in the way, and offers no deletion before', async () => {
    show(CLOSED, [...PROVISIONING, ...ADMIN]);
    const list = (await screen.findByText('Before the deletion can be asked for')).nextElementSibling as HTMLElement;
    expect(within(list).getAllByRole('listitem').map((x) => x.textContent)).toEqual(['The waiting time is not over.', 'Nobody has said that the full copy was received or is not wanted.', 'The files the customer put on hold were not counted since the closing.']);
    expect(screen.getByText('45 days')).toBeTruthy();
    expect(screen.getByText('Nothing was said yet')).toBeTruthy();
    expect(button('Ask to delete everything')).toBeNull();
    expect(button('Delete everything now')).toBeNull();
    expect(button('The customer stays: ask to open it again')).toBeTruthy();
    cleanup();
    show({ ...CLOSED, legalKeepDays: null, firstDay: null, unmet: ['errors.platform.offboarding.keep_not_set', 'errors.platform.offboarding.of_a_later_release'] }, PROVISIONING);
    expect(await screen.findByText('Not set on this server')).toBeTruthy();
    expect(screen.getByText(/Without it nothing can be deleted/)).toBeTruthy();
    expect(screen.getAllByRole('listitem')).toHaveLength(2); // a condition this page does not know is not left out
    cleanup();
    show(CLOSED, []);
    await screen.findByText('Before the deletion can be asked for');
    expect(screen.getAllByRole('button').map((b) => b.textContent)).toEqual(['Count now']);
  });

  it('R-3374: records what the customer said only with who, when and how', async () => {
    show(CLOSED, PROVISIONING);
    const dialog = await pressed('Record what the customer said');
    await userEvent.click(within(dialog).getByRole('button', { name: /What did the customer say/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Received' }));
    const words = within(screen.getByRole('dialog')).getByRole('textbox');
    await userEvent.type(words, 'By phone');
    await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Send' }));
    expect(sent).toEqual([]);
    await userEvent.type(words, ', Amina Shah, 5 July');
    await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Send' }));
    await waitFor(() => expect(sent).toEqual([{ url: `/api/platform/customers/${code}/offboarding/copy-statement`, body: { state: 'received', statement: 'By phone, Amina Shah, 5 July' } }]));
  });

  it('R-3375, R-3378: the deletion is asked for with the number of held files that was seen, and with the last day of copies elsewhere or that there are none', async () => {
    show(settled, PROVISIONING);
    const dialog = await pressed('Ask to delete everything');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Reason/ }), 'Waiting time is over');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Last day/ }), 'next year');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Which copies/ }), 'Machine backup');
    await userEvent.click(within(dialog).getByRole('checkbox', { name: /2 files on hold/ }));
    const send = within(dialog).getByRole('button', { name: 'Send' });
    await userEvent.click(send);
    expect(sent).toEqual([]); // not a day
    await userEvent.clear(within(dialog).getByRole('textbox', { name: /^Last day/ }));
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Last day/ }), '2028-03-19');
    await userEvent.click(send);
    await waitFor(() => expect(sent).toEqual([{ url: `/api/platform/customers/${code}/offboarding/delete-request`,
      body: { reason: 'Waiting time is over', filesHeld: 2, holdsSettled: true, noOutsideCopies: false, outsideCopiesUntil: '2028-03-19', outsideCopiesNote: 'Machine backup' } }]));
  });

  it('R-3372: only a platform administrator starts an approved deletion, by typing the customer code', async () => {
    show(APPROVED, PROVISIONING);
    expect(await screen.findByText(/A platform administrator starts it here/)).toBeTruthy();
    expect(button('Delete everything now')).toBeNull();
    cleanup();
    show(APPROVED, ADMIN);
    const dialog = await pressed('Delete everything now');
    const start = within(dialog).getByRole('button', { name: 'Delete everything now' });
    await userEvent.type(within(dialog).getByRole('textbox'), code.slice(0, -1));
    await userEvent.click(start);
    expect(sent).toEqual([]);
    await userEvent.type(within(dialog).getByRole('textbox'), code.slice(-1));
    await userEvent.click(start);
    await waitFor(() => expect(sent).toEqual([{ url: `/api/platform/customers/${code}/offboarding/delete`, body: { code } }]));
  });

  it('a step without a clear answer is "not known": the form stays, nothing is sent again by itself', async () => {
    show(APPROVED, ADMIN, () => Promise.reject(new TypeError('network')));
    const dialog = await pressed('Delete everything now');
    await userEvent.type(within(dialog).getByRole('textbox'), code);
    await userEvent.click(within(dialog).getByRole('button', { name: 'Delete everything now' }));
    expect(await within(dialog).findByText(/No clear answer came back/)).toBeTruthy();
    expect(sent).toHaveLength(1);
  });

  it('R-3376: shows the steps while it runs, and where and why it stopped, with the way on for an administrator only', async () => {
    const closing = { ...APPROVED.closing, status: 'deleting', deletionStartedAt: '2027-02-13T07:54:43Z', steps: DELETED.closing.steps.slice(0, 2) } as unknown as Leaving['closing'];
    show({ ...APPROVED, request: null, running: true, unmet: [], closing }, ADMIN);
    expect(await screen.findByText('The deletion is running.')).toBeTruthy();
    const states = () => screen.getAllByRole('listitem').map((x) => /Done|Running|Not yet/.exec(x.textContent ?? '')?.[0]);
    expect(states()).toEqual(['Done', 'Done', 'Done', 'Running', ...Array<string>(7).fill('Not yet')]);
    expect(button('Go on with the deletion')).toBeNull();
    cleanup();
    show({ ...APPROVED, request: null, unmet: [], closing: { ...closing, errorCode: 'server_unreachable', places: ['pk-1'] } }, ADMIN);
    expect(await screen.findByText(/cannot be taken back/)).toBeTruthy();
    expect(screen.getByText(/did not answer/).textContent).toContain('Where: pk-1');
    expect(states()).not.toContain('Running');
    await pressed('Go on with the deletion');
    cleanup();
    show({ ...APPROVED, closing: { ...APPROVED.closing, errorCode: 'word_of_a_later_release', places: [] } }, PROVISIONING);
    expect(await screen.findByText(/Nothing was touched/)).toBeTruthy();
    expect(button('Go on with the deletion')).toBeNull();
  });

  it('FR-KRN-TEN-10: shows the certificate with counts, what is kept and why, who did it and what could not be looked at, and saves it as a file with its signature', async () => {
    show(DELETED, PROVISIONING);
    const page = await screen.findByRole('region', { name: `Certificate of deletion ${CERTIFICATE.number}` });
    expect(page.textContent).toContain('Databases4');
    expect(within(page).getAllByRole('listitem')).toHaveLength(5);
    expect(page.textContent).toContain('asked by Test provisioning, approved by Test platform_admin, started by Test platform_admin');
    expect(page.textContent).toContain('pk-old');
    expect(page.textContent).toContain('Daily backup of the whole machine');
    const saved: Blob[] = [];
    vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: (b: Blob) => { saved.push(b); return 'blob:x'; }, revokeObjectURL: () => undefined }));
    await userEvent.click(within(page).getByRole('button', { name: 'Save the certificate file' }));
    const file = JSON.parse(await saved[0]!.text()) as Record<string, unknown>;
    expect(file.certificate).toEqual(CERTIFICATE.certificate);
    expect(JSON.parse(atob(String(file.signed)))).toMatchObject({ number: CERTIFICATE.number });
    expect([file.signature, file.public_key]).toEqual([CERTIFICATE.signature, CERTIFICATE.publicKey]);
    await pressed('Confirm that the other copies are gone');
    cleanup();
    show(DELETED, [], undefined, 'ur');
    expect(await screen.findByText(/ہمیشہ کے لیے حذف کر دیا گیا/)).toBeTruthy();
    expect(button('تصدیق کریں کہ دوسری نقلیں ختم ہو گئیں')).toBeNull();
  });

  it('R-3374: the second person reads who said what about the copy before they approve a deletion', () => {
    render(<I18nRoot locale="en"><LeavingRequest row={APPROVED.request as unknown as RequestRow} /></I18nRoot>);
    expect(screen.getByText(/delete everything of this customer for good/)).toBeTruthy();
    const text = screen.getAllByRole('listitem').map((x) => x.textContent).join(' | ');
    expect(text).toContain('Full copy: Not wanted. Recorded by Test provisioning. Amina Shah wrote on 3 July');
    expect(text).toContain('Files on hold: 0');
    expect(text).toContain('Daily backup of the whole machine');
    cleanup();
    render(<I18nRoot locale="en"><LeavingRequest row={{ ...APPROVED.request, kind: 'tenant_close', payload: { contact_name: 'Amina Shah', contact_email: 'amina@customer.test', agreed_until: '2031-01-31', repeats: 'D-1' } } as unknown as RequestRow} /></I18nRoot>);
    expect(screen.getByText('Contact: Amina Shah, amina@customer.test')).toBeTruthy();
    expect(screen.getByText(/certificate D-1/)).toBeTruthy();
    expect(screen.queryByText(/First ask the customer/)).toBeNull(); // a deletion that is repeated: there is no copy to make
    cleanup();
    render(<I18nRoot locale="en"><LeavingRequest row={{ ...APPROVED.request, kind: 'tenant_close', payload: { contact_name: 'Amina Shah', contact_email: 'amina@customer.test' } } as unknown as RequestRow} /></I18nRoot>);
    expect(screen.getByText(/First ask the customer: a full copy needs two people/)).toBeTruthy(); // R-3724: who approves reads it too
  });

  it('R-3725, R-3729: says what the customer is again when they stay, and in the certificate what nobody could look at', async () => {
    show({ ...CLOSED, closing: { ...CLOSED.closing, statusBefore: 'suspended' } }, PROVISIONING);
    expect(within(await pressed('The customer stays: ask to open it again')).getByText(/what it was before the closing \(Suspended\)/)).toBeTruthy();
    cleanup();
    show(DELETED, []);
    await screen.findByRole('region', { name: `Certificate of deletion ${CERTIFICATE.number}` });
    expect(screen.queryByText(/knows of no exchange folder|are no backups of the product/)).toBeNull();
    cleanup();
    certificate = { ...CERTIFICATE, certificate: { ...CERTIFICATE.certificate, exchange_folder_known: false, other_files_beside_backups: 2 } };
    show({ ...DELETED, closing: { ...DELETED.closing, otherFiles: ['notes.txt', 'list.csv'] } }, []);
    expect(await screen.findByText(/This server knows of no exchange folder/)).toBeTruthy();
    expect(screen.getByText(/2 files in the backup folder are no backups of the product/).textContent).toContain('notes.txt, list.csv');
  });
});

describe('FR-KRN-TEN-06 a customer moves to another server', () => {
  it('R-3379: shows where they are and the moves so far, and asks for a move to a server that takes databases', async () => {
    show(MOVE, PROVISIONING, () => json({}, 201), 'en', true);
    expect(await screen.findByText(`The customer is on server ${MOVE.cluster}.`)).toBeTruthy();
    expect((await screen.findByRole('table')).textContent).toContain(`Old database kept: ${MOVES[0]!.fromDatabase}`);
    const dialog = await pressed('Ask to move the customer');
    await userEvent.type(within(dialog).getByRole('textbox'), 'capacity');
    await userEvent.click(await within(dialog).findByRole('button', { name: /To server/ }));
    expect((await screen.findAllByRole('option')).map((o) => o.textContent)).toEqual(['pk-1']); // pk-2 is full
    await userEvent.click(screen.getByRole('option', { name: 'pk-1' }));
    await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Send' }));
    await waitFor(() => expect(sent).toEqual([{ url: `/api/platform/customers/${code}/move-request`, body: { toCluster: 'pk-1', reason: 'capacity' } }]));
  });

  it('R-3379: starts an approved move and ends one that was cut off', async () => {
    show({ ...MOVE, run: null, approvedTo: 'pk-1' }, PROVISIONING, undefined, 'en', true);
    let dialog = await pressed('Start the approved move to pk-1');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Start the approved move to pk-1' }));
    await waitFor(() => expect(sent.map((s) => s.url)).toEqual([`/api/platform/customers/${code}/move`]));
    cleanup();
    show({ ...MOVE, run: null, cutOff: true }, PROVISIONING, undefined, 'en', true);
    expect(await screen.findByText(/stays in maintenance/)).toBeTruthy();
    dialog = await pressed('End the move that was cut off');
    await userEvent.type(within(dialog).getByRole('textbox'), 'server stopped');
    await userEvent.click(within(dialog).getByRole('button', { name: 'End the move that was cut off' }));
    await waitFor(() => expect(sent).toEqual([{ url: `/api/platform/customers/${code}/move-abort`, body: { reason: 'server stopped' } }]));
    cleanup();
    show({ ...MOVE, run: null, cutOff: true }, [], undefined, 'en', true);
    await screen.findByText(/stays in maintenance/);
    expect(button('End the move that was cut off')).toBeNull();
  });
});
