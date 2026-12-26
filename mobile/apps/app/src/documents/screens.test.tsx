import { fireEvent, render, screen } from '@testing-library/react-native';
import { readLetters, readVaultEntries } from '@erp/mobile-api-client';
import { translate } from '@erp/mobile-i18n';
import type { Language } from '@erp/mobile-i18n';
import { LookProvider } from '../shell/ui';
import type { ProofController } from '../files/proof';
import type { DocumentsController } from './controller';
import { DocumentsScreen } from './screens';

const entries = readVaultEntries({ items: [
  { id: 'd1', documentType: 'degree', typeLabel: { en: 'Degree', ur: 'ڈگری' }, fieldClass: 'personal', status: 'requested', requestedDueDate: '2026-12-31', requestNote: 'Please attach the final transcript', overdue: false, rowVersion: 1 },
  { id: 'd2', documentType: 'policy', typeLabel: { en: 'Policy', ur: 'پالیسی' }, fieldClass: 'public', status: 'verified', title: 'Handbook', fileId: 'f2', expiryDate: '2027-06-30', rowVersion: 2 },
  { id: 'd3', documentType: 'id', typeLabel: { en: 'Identity', ur: 'شناخت' }, fieldClass: 'restricted', status: 'rejected', rejectedReason: 'Photo is not readable', rowVersion: 3 },
] });
const letters = readLetters({ items: [{ id: 'l1', letterType: 'experience', typeLabel: { en: 'Experience letter', ur: 'تجربہ کا خط' }, letterNo: 'L-7', status: 'issued', issuedAt: '2026-12-01T05:00:00Z', rowVersion: 2 }, { id: 'l2', letterType: 'x', typeLabel: { en: 'Salary letter' }, status: 'pending_approval', rowVersion: 1 }] });
const shelf = {
  entries, letters, types: [{ code: 'degree', label: { en: 'Degree', ur: 'ڈگری' }, category: 'education', expires: false, fieldClass: 'personal', hrOnly: false }],
  letterTypes: [{ code: 'experience', label: { en: 'Experience letter', ur: 'تجربہ کا خط' }, needsApproval: false, selfService: true }],
  policy: { documentsCacheAllowed: true, downloadAllowedTypes: ['pdf'] }, kept: [],
};

function fake(overrides: Partial<Record<keyof DocumentsController, unknown>> = {}): DocumentsController & Record<string, jest.Mock> {
  return {
    ownerType: 'hrm.employee_documents',
    shelf: jest.fn(async () => ({ kind: 'server', value: shelf })),
    keptOnDevice: jest.fn(async () => []),
    open: jest.fn(async () => ({ kind: 'server', value: { bytes: new TextEncoder().encode('%PDF-1.7'), kind: 'other', fileName: 'a.pdf', contentType: 'application/pdf', secure: true, fromDevice: false } })),
    mayKeep: jest.fn(() => false),
    mayHandOn: jest.fn(() => false),
    keep: jest.fn(async () => 'kept'),
    unkeep: jest.fn(async () => undefined),
    startDocument: jest.fn(async () => ({ kind: 'started', entry: entries[0] })),
    handIn: jest.fn(async () => ({ kind: 'done', entry: entries[0] })),
    askForLetter: jest.fn(async () => ({ kind: 'done', letter: letters[0] })),
    acknowledge: jest.fn(async () => ({ kind: 'done' })),
    ...overrides,
  } as unknown as DocumentsController & Record<string, jest.Mock>;
}
const proof = { list: jest.fn(async () => ({ kind: 'server', value: [] })), add: jest.fn(async () => ({ kind: 'added', name: 'scan.jpg' })) } as unknown as ProofController & Record<string, jest.Mock>;

const wrap = async (language: Language, ui: React.ReactElement) => await render(<LookProvider language={language} themeName="light" primary={null}>{ui}</LookProvider>);
const rendered = () => JSON.stringify(screen.toJSON());

describe('documents screens (S1.68c; FR-HRM-MOB-70 to -73, MUX-05, MUX-08, MSEC-10)', () => {
  for (const language of ['en', 'ur'] as const) {
    const t = (key: Parameters<typeof translate>[1], values?: Record<string, string | number>) => translate(language, key, values);
    const name = (en: string, ur: string) => (language === 'ur' ? ur : en);

    it(`${language}: MOB-70: what HR asked for comes first with its note and reason, each entry has a status chip, and layout follows the language`, async () => {
      await wrap(language, <DocumentsScreen controller={fake()} proof={proof} />);
      expect(await screen.findByText(t('dc.waiting.title', { count: 2 }))).toBeTruthy();
      expect(screen.getByText('Please attach the final transcript')).toBeTruthy();
      expect(screen.getByText(t('dc.rejected_reason', { reason: 'Photo is not readable' }))).toBeTruthy();
      expect(screen.getByLabelText(t('dc.chip.requested'))).toBeTruthy();
      expect(screen.getByLabelText(t('dc.chip.verified'))).toBeTruthy();
      expect(screen.getByLabelText(t('dc.chip.rejected'))).toBeTruthy();
      expect(rendered()).not.toMatch(/"(dc|fl|errors)\.[a-z_.]+"/);
      expect(rendered()).toContain(language === 'ur' ? '"direction":"rtl"' : '"direction":"ltr"');
    });

    it(`${language}: MOB-73: handing in goes file first: the file block and the hand-in button, and the server's gap is said in words`, async () => {
      const controller = fake({ handIn: jest.fn(async () => ({ kind: 'gaps', gaps: ['expiryDate'] })) });
      await wrap(language, <DocumentsScreen controller={controller} proof={proof} />);
      await fireEvent.press((await screen.findAllByLabelText(t('dc.handin.button')))[0] as never);
      expect(await screen.findByText(t('fl.title'))).toBeTruthy();
      expect(screen.getByLabelText(t('fl.take_photo'))).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('dc.handin.send')));
      expect(controller.handIn).toHaveBeenCalled();
      expect(await screen.findByText(t('dc.gap.expiryDate'))).toBeTruthy();
    });

    it(`${language}: MOB-70: a protected file says so and offers neither keeping nor handing on; an allowed one offers both`, async () => {
      const controller = fake();
      await wrap(language, <DocumentsScreen controller={controller} proof={proof} />);
      await fireEvent.press(await screen.findByLabelText(t('dc.open')));
      expect(await screen.findByText(t('dc.view.secure_note'))).toBeTruthy();
      expect(screen.queryByLabelText(t('dc.keep.button'))).toBeNull();
      expect(screen.queryByLabelText(t('dc.share.button'))).toBeNull();
    });

    it(`${language}: MOB-72: where the company allows it a file can be kept and handed on, and the answer is said`, async () => {
      const controller = fake({ mayKeep: jest.fn(() => true), mayHandOn: jest.fn(() => true), open: jest.fn(async () => ({ kind: 'server', value: { bytes: new TextEncoder().encode('%PDF-1.7'), kind: 'other', fileName: 'a.pdf', contentType: 'application/pdf', secure: false, fromDevice: false } })) });
      await wrap(language, <DocumentsScreen controller={controller} proof={proof} />);
      await fireEvent.press(await screen.findByLabelText(t('dc.open')));
      await fireEvent.press(await screen.findByLabelText(t('dc.keep.button')));
      expect(controller.keep).toHaveBeenCalled();
      expect(await screen.findByText(t('dc.keep.kept'))).toBeTruthy();
      expect(screen.getByLabelText(t('dc.share.button'))).toBeTruthy();
    });

    it(`${language}: MOB-73: an issued letter opens and is acknowledged, a letter still being prepared cannot be opened, and a letter can be asked for`, async () => {
      const controller = fake();
      await wrap(language, <DocumentsScreen controller={controller} proof={proof} initial="letters" />);
      expect((await screen.findAllByText(name('Experience letter', 'تجربہ کا خط'))).length).toBe(2); // the row and the button to ask for another
      expect(screen.getAllByLabelText(t('dc.open'))).toHaveLength(1);
      expect(screen.getByLabelText(t('dc.letter.chip.pending'))).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('dc.letter.acknowledge')));
      expect(controller.acknowledge).toHaveBeenCalled();
      expect(await screen.findByText(t('dc.letter.acknowledged'))).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(name('Experience letter', 'تجربہ کا خط'), { exact: true } as never));
      expect(controller.askForLetter).toHaveBeenCalledWith('experience');
    });

    it(`${language}: MSEC-09: a letter that states the salary asks for the password first and opens after it; a wrong one is said`, async () => {
      const proofs = [{ kind: 'failed' }, { kind: 'ok' }];
      const opened = { kind: 'server', value: { bytes: new TextEncoder().encode('%PDF-1.7'), kind: 'other', fileName: 'a.pdf', contentType: 'application/pdf', secure: true, fromDevice: false } };
      const open = jest.fn().mockResolvedValueOnce({ kind: 'error', code: 'errors.iam.step_up.required' }).mockResolvedValue(opened);
      const controller = fake({ open, prove: jest.fn(async () => proofs.shift()) });
      await wrap(language, <DocumentsScreen controller={controller} proof={proof} initial="letters" />);
      await fireEvent.press((await screen.findAllByLabelText(t('dc.open')))[0] as never);
      await fireEvent.changeText(await screen.findByLabelText(t('py.proof.password')), 'secret');
      await fireEvent.press(screen.getByLabelText(t('py.proof.confirm')));
      expect(await screen.findByText(t('py.proof.failed'))).toBeTruthy();
      expect(open).toHaveBeenCalledTimes(1);
      await fireEvent.press(screen.getByLabelText(t('py.proof.confirm')));
      expect(await screen.findByText(t('dc.view.secure_note'))).toBeTruthy();
      expect(controller.prove).toHaveBeenCalledWith({ password: 'secret' });
      expect(open).toHaveBeenCalledTimes(2);
    });

    it(`${language}: MOB-72: without a connection the lists say so and the files kept on the phone still open`, async () => {
      const controller = fake({ shelf: jest.fn(async () => ({ kind: 'offline' })), keptOnDevice: jest.fn(async () => [{ id: 'd2', kind: 'document', title: 'Handbook', fileName: 'h.pdf', contentType: 'application/pdf', savedAt: '2026-12-10T05:00:00Z' }]) });
      await wrap(language, <DocumentsScreen controller={controller} proof={proof} />);
      expect(await screen.findByText(t('dc.needs_connection'))).toBeTruthy();
      await fireEvent.press(screen.getAllByLabelText(t('dc.tab.device'))[0] as never);
      expect(await screen.findByText('Handbook')).toBeTruthy();
    });
  }
});
