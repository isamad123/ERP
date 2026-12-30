import { act, fireEvent, render, screen } from '@testing-library/react-native';
import { readChangeRows, readChangeRules, readOwnBank, readProfile, readProfileSummary } from '@erp/mobile-api-client';
import { translate } from '@erp/mobile-i18n';
import type { Language } from '@erp/mobile-i18n';
import { LookProvider } from '../shell/ui';
import type { ProfileController } from './controller';
import { ProfileScreen } from './screens';

const profile = readProfile({
  employmentId: 'e1', employeeNo: 'E-1', status: 'active', joiningDate: '2024-03-01',
  person: { firstName: 'Ayesha', lastName: 'Khan', nameLocal: 'عائشہ خان', gender: 'female', dateOfBirth: '1990-05-17', maritalStatus: 'single' },
  contacts: [{ id: 'c1', kind: 'mobile', value: '03001234567', isPrimary: true }],
  addresses: [{ id: 'a1', kind: 'current', address: { line1: '12 Garden Road', city: 'Karachi' }, validFrom: '2024-03-01' }],
  relations: [{ id: 'r1', relation: 'spouse', fullName: 'Bilal Ahmed', phone: '03111111111', isEmergencyContact: true, isDependent: false }],
  identifiers: [{ id: 'i1', kind: 'cnic', last4: '4567' }],
});
const summary = readProfileSummary({
  employmentId: 'e1',
  job: { title: 'Accounts Officer', orgUnit: { code: 'FIN', name: { en: 'Finance', ur: 'مالیات' } }, manager: { employmentId: 'm1', employeeNo: 'E-9', name: 'Sara Ali' } },
  qualifications: [{ id: 'q1', kind: 'education', title: 'BSc Computer Science', institution: 'Test University' }],
  photo: { fileId: null, mode: 'approval', waiting: false, personId: 'p1' },
  mobile: { documentsCacheAllowed: false, downloadAllowedTypes: [], bankRevealSeconds: 15 },
});
const rules = readChangeRules({
  kinds: [{ kind: 'contact', mode: 'direct' }, { kind: 'emergency_contact', mode: 'direct' }, { kind: 'address', mode: 'approval' }, { kind: 'dependent', mode: 'not_allowed' }, { kind: 'marital_status', mode: 'approval' }],
  contactKinds: ['mobile', 'email'], addressKinds: ['current'], relations: [{ code: 'spouse', name: { en: 'Spouse', ur: 'شریک حیات' } }], maritalStatuses: [{ code: 'single', name: { en: 'Single', ur: 'غیر شادی شدہ' } }],
});
const changes = readChangeRows({ items: [{ id: 'k1', kind: 'address', status: 'submitted', summary: 'line1: 5 Park Road', instanceId: 'w1' }, { id: 'k2', kind: 'photo', status: 'applied', summary: 'photo' }] });

const ACCOUNT = { id: 'a1', paymentMode: 'bank_transfer', bankId: 'k1', accountTitle: 'Ayesha Khan', accountNumber: null, iban: 'PK**********9876', splitKind: 'remainder', validFrom: '2024-03-01', rowVersion: 3 };
const own = readOwnBank({ items: [ACCOUNT], upcoming: [], firstDay: '2027-01-10', mayAsk: true, request: null });

function fake(overrides: Partial<Record<keyof ProfileController, unknown>> = {}): ProfileController & Record<string, jest.Mock> {
  return {
    load: jest.fn(async () => ({ kind: 'server', value: { profile, summary, rules, changes } })),
    photo: jest.fn(async () => null),
    bank: jest.fn(async () => ({ kind: 'server', value: own })),
    banks: jest.fn(async () => ({ kind: 'server', value: [{ id: 'k1', name: { en: 'Own Bank', ur: 'اپنا بینک' } }, { id: 'k2', name: { en: 'Second Bank', ur: 'دوسرا بینک' } }] })),
    askBank: jest.fn(async () => ({ kind: 'needs_proof' })),
    withdrawBank: jest.fn(async () => ({ kind: 'done' })),
    reveal: jest.fn(async () => ({ kind: 'needs_proof' })),
    send: jest.fn(async () => ({ kind: 'sent', status: 'applied' })),
    phoneDrafts: jest.fn(async () => []),
    deletePhoneDraft: jest.fn(async () => undefined),
    withdraw: jest.fn(async () => ({ kind: 'done' })),
    choosePhoto: jest.fn(async () => ({ kind: 'problems', problems: ['too_small', 'looks_flat'], file: { name: 'x.jpg', contentType: 'image/jpeg', bytes: new Uint8Array(3) } })),
    sendPhoto: jest.fn(async () => ({ kind: 'sent', status: 'submitted' })),
    ...overrides,
  } as unknown as ProfileController & Record<string, jest.Mock>;
}

const wrap = async (language: Language, ui: React.ReactElement) => await render(<LookProvider language={language} themeName="light" primary={null}>{ui}</LookProvider>);
const rendered = () => JSON.stringify(screen.toJSON());

describe('profile screens (S1.68c; FR-HRM-MOB-60 to -63, MUX-05, MUX-08, MSEC-11)', () => {
  for (const language of ['en', 'ur'] as const) {
    const t = (key: Parameters<typeof translate>[1], values?: Record<string, string | number>) => translate(language, key, values);

    it(`${language}: MOB-60: the profile shows its sections, the masked identity numbers and a change button only for the kinds the company allows; layout follows the language`, async () => {
      await wrap(language, <ProfileScreen controller={fake()} />);
      expect(await screen.findByText(t('pf.sec.job'))).toBeTruthy();
      expect(screen.getByText(/Accounts Officer/)).toBeTruthy();
      expect(screen.getByText(`${t('pf.f.unit')}: ${language === 'ur' ? 'مالیات' : 'Finance'}`)).toBeTruthy();
      expect(screen.getByText(`${t('pf.f.manager')}: Sara Ali`)).toBeTruthy();
      expect(screen.getByText('CNIC: ••••4567')).toBeTruthy();
      expect(screen.getByText(/BSc Computer Science/)).toBeTruthy();
      expect(screen.getByLabelText(t('pf.change.address'))).toBeTruthy();
      expect(screen.queryByLabelText(t('pf.change.add_dependent'))).toBeNull(); // not allowed by the company: not offered
      expect(rendered()).not.toMatch(/"(pf|dc|fl|errors)\.[a-z_.]+"/);
      expect(rendered()).toContain(language === 'ur' ? '"direction":"rtl"' : '"direction":"ltr"');
    });

    it(`${language}: MOB-62: a change form sends what was typed and says whether it applied or waits for HR; a refusal is plain words next to the field`, async () => {
      const controller = fake({ send: jest.fn(async () => ({ kind: 'refused', code: 'errors.hrm.field.unknown_code', field: 'value' })) });
      await wrap(language, <ProfileScreen controller={controller} />);
      await fireEvent.press(await screen.findByLabelText(t('pf.change.add_contact')));
      await fireEvent.changeText(screen.getByLabelText(t('pf.field.value')), '03007654321');
      await fireEvent.press(screen.getByLabelText(t('pf.send')));
      expect(controller.send).toHaveBeenCalledWith({ kind: 'contact', entityId: null, proposed: { kind: 'mobile', value: '03007654321', isPrimary: false } }, null);
      expect(await screen.findByText(t('pf.reason.generic'))).toBeTruthy();
      expect(rendered()).not.toContain('errors.hrm.field');
    });

    it(`${language}: MOB-61: the number is hidden; a reveal asks for the password, shows the full value and hides it again by itself`, async () => {
      jest.useFakeTimers();
      try {
        const reveal = jest.fn().mockResolvedValueOnce({ kind: 'needs_proof' }).mockResolvedValueOnce({ kind: 'revealed', value: { accountNumber: null, iban: 'PK36MEZN0000000000009876' } });
        await wrap(language, <ProfileScreen controller={fake({ reveal })} />);
        await fireEvent.press(screen.getByLabelText(t('pf.tab.bank')));
        expect(await screen.findByText('PK**********9876')).toBeTruthy();
        await fireEvent.press(screen.getByLabelText(t('pf.reveal.show')));
        await fireEvent.changeText(screen.getByLabelText(t('pf.reveal.password')), 'secret');
        await fireEvent.press(screen.getByLabelText(t('pf.reveal.confirm')));
        expect(reveal).toHaveBeenLastCalledWith('a1', { password: 'secret' });
        expect(screen.getByText('PK36MEZN0000000000009876')).toBeTruthy();
        expect(screen.queryByDisplayValue('secret')).toBeNull(); // the password field is gone
        await act(async () => { jest.advanceTimersByTime(15_000); });
        expect(screen.queryByText('PK36MEZN0000000000009876')).toBeNull();
        expect(screen.getByText('PK**********9876')).toBeTruthy();
      } finally {
        jest.useRealTimers();
      }
    });

    it(`${language}: G4 MOB-62: the bank tab asks for a new account with the password, sends it once and says that it waits`, async () => {
      const askBank = jest.fn().mockResolvedValueOnce({ kind: 'needs_proof' }).mockResolvedValueOnce({ kind: 'done' });
      await wrap(language, <ProfileScreen controller={fake({ askBank })} />);
      await fireEvent.press(screen.getByLabelText(t('pf.tab.bank')));
      await fireEvent.press(await screen.findByLabelText(t('pf.ask.new')));
      await fireEvent.press(screen.getByLabelText(t('pf.send')));
      expect(screen.getByText(t('pf.gap', { field: t('pf.ask.bank') }))).toBeTruthy();
      expect(askBank).not.toHaveBeenCalled();
      await fireEvent.changeText(screen.getByLabelText(t('pf.ask.bank')), language === 'ur' ? 'دوسرا' : 'second');
      await fireEvent.press(screen.getByLabelText(language === 'ur' ? 'دوسرا بینک' : 'Second Bank'));
      await fireEvent.changeText(screen.getByLabelText(t('pf.ask.title')), 'Ayesha Khan');
      await fireEvent.changeText(screen.getByLabelText(t('pf.ask.iban')), 'PK36MEZN0000000000001234');
      await fireEvent.press(screen.getByLabelText(t('pf.send')));
      await fireEvent.changeText(screen.getByLabelText(t('pf.reveal.password')), 'secret');
      await fireEvent.press(screen.getByLabelText(t('pf.send')));
      expect(askBank).toHaveBeenLastCalledWith([
        { action: 'add', validFrom: '2027-01-10', paymentMode: 'bank_transfer', bankId: 'k2', accountTitle: 'Ayesha Khan', iban: 'PK36MEZN0000000000001234', splitKind: 'remainder' },
        { action: 'end', id: 'a1', rowVersion: 3, validTo: '2027-01-10' },
      ], { password: 'secret' });
      expect(await screen.findByText(t('pf.ask.sent'))).toBeTruthy();
      expect(rendered()).not.toContain('PK36MEZN0000000000001234');
      expect(rendered()).not.toMatch(/"(pf|dc|fl|errors)\.[a-z_.]+"/);
    });

    it(`${language}: R-3714, R-3716: accounts changed meanwhile are said and read again on the way back; one planned for later is named`, async () => {
      const planned = readOwnBank({ items: [{ ...ACCOUNT, validTo: '2027-02-01' }], upcoming: [{ ...ACCOUNT, id: 'a2', iban: 'PK**********5555', validFrom: '2027-02-01' }], firstDay: '2027-01-10', mayAsk: true, request: null });
      const bank = jest.fn(async () => ({ kind: 'server', value: planned }));
      const controller = fake({ bank, askBank: jest.fn(async () => ({ kind: 'refused', code: 'errors.hrm.bank_account.stale' })) });
      await wrap(language, <ProfileScreen controller={controller} />);
      await fireEvent.press(screen.getByLabelText(t('pf.tab.bank')));
      await fireEvent.press(await screen.findByLabelText(t('pf.ask.new')));
      expect(screen.getByText(new RegExp('PK\\*+5555.*' + (language === 'ur' ? 'ایک دن پہلے تک' : 'until the day before')))).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('pf.bank.mode.cash')));
      await fireEvent.press(screen.getByLabelText(t('pf.send')));
      expect(await screen.findByText(t('pf.reason.bank_stale'))).toBeTruthy();
      const before = bank.mock.calls.length;
      await fireEvent.press(screen.getByLabelText(t('pf.cancel')));
      expect(bank.mock.calls.length).toBe(before + 1);
    });

    it(`${language}: G4 MOB-62: a waiting request is shown and taken back, a refused one says why, and a company that takes none says whom to ask`, async () => {
      const waiting = readOwnBank({ items: [ACCOUNT], upcoming: [], firstDay: '2027-01-10', mayAsk: true, request: { id: 'r1', status: 'pending', requestedAt: '2027-01-09T05:00:00Z', reason: null, changes: [{ last4: '1234' }] } });
      const controller = fake({ bank: jest.fn(async () => ({ kind: 'server', value: waiting })) });
      await wrap(language, <ProfileScreen controller={controller} />);
      await fireEvent.press(screen.getByLabelText(t('pf.tab.bank')));
      expect(await screen.findByText('••••1234')).toBeTruthy();
      expect(screen.queryByLabelText(t('pf.ask.new'))).toBeNull(); // one at a time
      await fireEvent.press(screen.getByLabelText(t('pf.requests.withdraw')));
      expect(controller.withdrawBank).toHaveBeenCalledWith('r1');
      expect(await screen.findByText(t('pf.withdrawn'))).toBeTruthy();
      await screen.unmount();
      await wrap(language, <ProfileScreen controller={fake({ bank: jest.fn(async () => ({ kind: 'server', value: { ...waiting, mayAsk: false, request: { ...waiting.request, status: 'rejected', reason: 'Not your name' } } })) })} />);
      await fireEvent.press(screen.getByLabelText(t('pf.tab.bank')));
      expect(await screen.findByText('Not your name')).toBeTruthy();
      expect(screen.getByText(t('pf.reason.bank_own_requests_off'))).toBeTruthy();
      expect(screen.queryByLabelText(t('pf.ask.new'))).toBeNull();
    });

    it(`${language}: MOB-63: a picture that fails the device checks is told why and cannot be sent`, async () => {
      await wrap(language, <ProfileScreen controller={fake()} />);
      await fireEvent.press(await screen.findByLabelText(t('pf.photo.change')));
      expect(screen.getByText(t('pf.photo.note_approval'))).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('fl.take_photo')));
      expect(await screen.findByText(`${t('pf.photo.p.too_small')} ${t('pf.photo.p.looks_flat')}`)).toBeTruthy();
      expect(screen.queryByLabelText(t('pf.photo.send'))).toBeNull();
    });

    it(`${language}: MOB-62: my requests show a chip with a word, the HR return reason and a withdraw button only while waiting`, async () => {
      const controller = fake();
      await wrap(language, <ProfileScreen controller={controller} />);
      await fireEvent.press(screen.getByLabelText(t('pf.tab.requests')));
      expect(await screen.findByLabelText(t('pf.chip.pending'))).toBeTruthy();
      expect(screen.getByLabelText(t('pf.chip.applied'))).toBeTruthy();
      expect(screen.queryByText('photo')).toBeNull(); // a photo request never shows an id or a raw summary
      await fireEvent.press(screen.getByLabelText(t('pf.requests.withdraw')));
      expect(controller.withdraw).toHaveBeenCalledTimes(1);
    });
  }
});

describe('G14: a sent-back change and its proof (FR-HRM-SSP-12, FR-HRM-MOB-62, FR-HRM-WSP-20)', () => {
  const back = readChangeRows({ items: [{ id: 'k9', kind: 'address', status: 'submitted', summary: 'line1: 1 Wrong Road', instanceId: 'w9', returned: true, returnReason: 'wrong street', canResend: true, rowVersion: 4, proposed: { kind: 'current', address: { line1: '1 Wrong Road', city: 'Lahore' } } }] });

  it('opens with what was typed, sends it again with the version seen and offers the files of the change', async () => {
    const resend = jest.fn(async () => ({ kind: 'sent', status: 'submitted' }));
    const controller = fake({ load: jest.fn(async () => ({ kind: 'server', value: { profile, summary, rules, changes: back } })), resend });
    const proof = { list: jest.fn(async () => ({ kind: 'server', value: [{ id: 'f1', fileName: 'proof.pdf' }] })), add: jest.fn() } as never;
    await wrap('en', <ProfileScreen controller={controller} proof={proof} />);
    await fireEvent.press(await screen.findByLabelText(translate('en', 'pf.tab.requests')));
    await fireEvent.press(await screen.findByLabelText(translate('en', 'fl.title')));
    expect(await screen.findByText('proof.pdf')).toBeTruthy();
    await fireEvent.press(screen.getByLabelText(translate('en', 'pf.requests.resend')));
    await fireEvent.changeText(screen.getByLabelText(translate('en', 'pf.field.line1')), '2 Right Road');
    await fireEvent.press(screen.getByLabelText(translate('en', 'pf.send')));
    expect(resend).toHaveBeenCalledWith('k9', 4, expect.objectContaining({ kind: 'address', proposed: expect.objectContaining({ address: expect.objectContaining({ line1: '2 Right Road', city: 'Lahore' }) }) }));
  });
});
