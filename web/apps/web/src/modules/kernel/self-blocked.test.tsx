// The files the virus scan blocked (G26, B115; FR-KRN-DOC-02, R-3924), fed with real answers of the server (R-3441): a name only where the server gives one, and plain words for everything it keeps back.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import HIDDEN from '../../../../../../tests/WebAnswers/blocked-file-hidden.json';
import OWN from '../../../../../../tests/WebAnswers/blocked-file-own.json';
import { json, shell, show } from '../admin/access-test-support';
import BlockedFilesScreen from './self-blocked';

const serve = (answer: () => Response) => vi.stubGlobal('fetch', vi.fn(async () => answer()));
const open = (element: React.ReactNode, permissions: string[]) => show('/', '/', element, shell(permissions));
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('G26 B115 FR-KRN-DOC-02 the files the virus scan blocked', () => {
  it('names a file for whoever may know it and says for the others only that there is one', async () => {
    serve(() => json({ files: [OWN, { ...HIDDEN, ownerType: 'hrm.employee_documents' }, { ...HIDDEN, fileId: 'secret', ownerType: null }], more: false }));
    open(<BlockedFilesScreen />, []);
    const own = (await screen.findByRole('rowheader', { name: OWN.fileName })).closest('tr')!;
    expect(within(own).getByText('you')).toBeTruthy();
    const [paper, secret] = screen.getAllByRole('rowheader', { name: 'Name not shown' }).map((x) => x.closest('tr')!);
    expect(within(paper!).getByText('Employee documents')).toBeTruthy();
    expect(within(secret!).getByText('Not shown')).toBeTruthy();
    expect(screen.getByText('The name is shown to whoever may read the record.')).toBeTruthy();
  });

  it('says that there is none, and offers to read again when it cannot be read', async () => {
    serve(() => json({ files: [], more: false }));
    open(<BlockedFilesScreen />, []);
    expect(await screen.findByText('No file is blocked')).toBeTruthy();
    cleanup();
    serve(() => json({ title: 'errors.unexpected' }, 500));
    open(<BlockedFilesScreen />, []);
    expect(await screen.findByRole('button', { name: 'Try again' })).toBeTruthy();
  });
});
