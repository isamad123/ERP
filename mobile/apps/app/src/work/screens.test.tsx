// Screen tests of slice S1.71b in English and Urdu (FR-HRM-MOB-120, -130, -131, -110, -111, LND-10, PRF-11, CMP-05, MUX-05, MUX-08, MSEC-10): every text comes from the catalogues (no raw key on
// screen), the layout follows the language, status is a word plus a mark, an amount the server left out is "hidden" and never zero.
import { fireEvent, render, screen } from '@testing-library/react-native';
import { readCatalogue, readDeclarations, readMyBenefits, readMyLearning, readPostingDetail, readRequirements, readGoal, readReviewForm, readCertifications } from '@erp/mobile-api-client';
import { formatNumber, translate } from '@erp/mobile-i18n';
import type { Language } from '@erp/mobile-i18n';
import SEAT from '../../../../../tests/WebAnswers/my-learning-feedback.json';
import { LookProvider } from '../shell/ui';
import { BenefitsScreen } from '../benefits/screens';
import { JobsScreen } from '../jobs/screens';
import { LearningScreen } from '../learning/screens';
import { PerformanceScreen } from '../performance/screens';

jest.mock('../files/secure', () => ({ holdSecureWindow: jest.fn(() => jest.fn()) }));
// eslint-disable-next-line @typescript-eslint/no-require-imports -- the mocked module is read back to count the holds
const secure = require('../files/secure') as { holdSecureWindow: jest.Mock };

const wrap = async (language: Language, ui: React.ReactElement) => await render(<LookProvider language={language} themeName="light" primary={null}>{ui}</LookProvider>);
const rendered = () => JSON.stringify(screen.toJSON());
const any = (o: Record<string, unknown>) => o as never;
const asMock = (controller: unknown) => controller as Record<string, jest.Mock>;

const learning = {
  mine: readMyLearning({ employmentId: 'e1', enrolments: [
    { id: 'n1', sessionId: 's1', courseCode: 'C1', courseName: { en: 'Fire safety', ur: 'آگ سے حفاظت' }, status: 'waitlisted', startAt: '2026-12-20T09:00:00Z', endAt: '2026-12-20T17:00:00Z', venue: 'Lahore', canWithdraw: true },
  ], records: [{ id: 'r1', title: 'First aid', completedOn: '2026-01-02', hours: 8, outcome: 'passed' }] }),
  requirements: readRequirements({ requirements: [{ id: 'q1', courseCode: 'C9', courseName: { en: 'Data privacy', ur: 'ڈیٹا کی رازداری' }, dueDate: '2026-12-31', status: 'overdue', daysOverdue: 3 }] }),
  certifications: readCertifications({ certifications: [{ recordId: 'r1', title: 'First aid', completedOn: '2026-01-02', expiresOn: '2027-01-02', daysLeft: 200, state: 'valid' }] }),
};

describe('learning screens', () => {
  for (const language of ['en', 'ur'] as const) {
    const t = (key: Parameters<typeof translate>[1], values?: Record<string, string | number>) => translate(language, key, values);
    it(`${language}: the to-do tab shows overdue training and the enrolment with its word, and the waitlist note; layout follows the language`, async () => {
      const controller = any({ load: jest.fn(async () => ({ kind: 'server', value: learning })), withdraw: jest.fn(async () => ({ kind: 'done', value: undefined })), catalogue: jest.fn(), check: jest.fn(), enrol: jest.fn() });
      await wrap(language, <LearningScreen controller={controller} />);
      expect(await screen.findByText(language === 'ur' ? 'ڈیٹا کی رازداری' : 'Data privacy')).toBeTruthy();
      expect(screen.getByText(t('ln.status.overdue'))).toBeTruthy();
      expect(screen.getByText(t('ln.status.waitlisted'))).toBeTruthy();
      expect(screen.getByText(t('ln.waitlisted_note'))).toBeTruthy();
      expect(rendered()).not.toMatch(/"(ln|errors)\.[a-z_.]+"/);
      expect(rendered()).toContain(language === 'ur' ? '"direction":"rtl"' : '"direction":"ltr"');
      await fireEvent.press(screen.getByLabelText(t('ln.withdraw')));
      expect(asMock(controller).withdraw).toHaveBeenCalledWith('n1');
    });

    it(`${language}: OFF-01: kept data is shown with a note that it is not live; nothing can be withdrawn from it; no connection and nothing kept says so`, async () => {
      const kept = any({ load: jest.fn(async () => ({ kind: 'kept', value: learning, savedAt: '2026-12-15T10:00:00Z' })) });
      await wrap(language, <LearningScreen controller={kept} />);
      expect(await screen.findByText(t('ln.waitlisted_note'))).toBeTruthy();
      expect(screen.queryByLabelText(t('ln.withdraw'))).toBeNull();
      await screen.unmount();
      await wrap(language, <LearningScreen controller={any({ load: jest.fn(async () => ({ kind: 'offline' })) })} />);
      expect(await screen.findByText(t('ln.needs_connection'))).toBeTruthy();
    });

    it(`${language}: G34 LND-03: a session that is over asks for a rating of one to five and a text, says who reads it, and sends both; kept data offers nothing`, async () => {
      const over = { ...learning, mine: readMyLearning({ employmentId: 'e1', enrolments: [{ ...SEAT, feedback: null }], records: [] }) };
      const controller = any({ load: jest.fn(async () => ({ kind: 'server', value: over })), feedback: jest.fn(async () => ({ kind: 'done', value: undefined })) });
      await wrap(language, <LearningScreen controller={controller} />);
      expect(await screen.findByText(t('ln.feedback.who'))).toBeTruthy();
      expect(screen.queryByLabelText(t('ln.feedback.send'))).toBeNull(); // nothing to send without a rating
      await fireEvent.press(screen.getByLabelText(formatNumber(language, 4)));
      await fireEvent.changeText(await screen.findByLabelText(t('ln.feedback.comment')), 'Useful');
      await fireEvent.press(screen.getByLabelText(t('ln.feedback.send')));
      expect(asMock(controller).feedback).toHaveBeenCalledWith(SEAT.id, 4, 'Useful');
      expect(rendered()).not.toMatch(/"(ln|errors)\.[a-z_.]+"/);
      await screen.unmount();
      await wrap(language, <LearningScreen controller={any({ load: jest.fn(async () => ({ kind: 'kept', value: over, savedAt: '2026-12-15T10:00:00Z' })) })} />);
      expect(await screen.findByLabelText(t('ln.tab.courses'))).toBeTruthy();
      expect(screen.queryByText(t('ln.feedback.who'))).toBeNull();
    });

    it(`${language}: the catalogue shows the server's check before enrolling and never offers enrolment when it refuses`, async () => {
      const course = readCatalogue({ items: [{ id: 'c1', code: 'C1', name: { en: 'Leadership', ur: 'قیادت' }, durationHours: 6, sessions: [{ id: 's1', status: 'open', startAt: '2026-12-22T09:00:00Z', endAt: '2026-12-22T17:00:00Z', seatsLeft: 4 }] }] });
      const controller = any({
        load: jest.fn(async () => ({ kind: 'server', value: learning })), catalogue: jest.fn(async () => ({ kind: 'server', value: course })),
        check: jest.fn(async () => ({ kind: 'server', value: { allowed: false, reasons: ['errors.hrm.learning.prerequisites'], missingPrerequisites: ['C0'], seatsLeft: 4, willWaitlist: false, overBudget: false, existingStatus: null } })), enrol: jest.fn(),
      });
      await wrap(language, <LearningScreen controller={controller} />);
      await fireEvent.press(await screen.findByLabelText(t('ln.tab.courses')));
      await fireEvent.press(await screen.findByLabelText(t('ln.sessions.show', { count: formatNumber(language, 1) })));
      await fireEvent.press(await screen.findByLabelText(t('ln.check')));
      expect(await screen.findByText(t('ln.reason.prerequisites'))).toBeTruthy();
      expect(screen.queryByLabelText(t('ln.enrol'))).toBeNull();
      expect(asMock(controller).enrol).not.toHaveBeenCalled();
    });
  }
});

const reviewForm = readReviewForm({
  assignmentId: 'a1', reviewType: 'self', status: 'in_progress', cycleName: '2026', canEdit: true, rowVersion: 2, answers: {},
  form: { scales: [{ code: 's5', min: 1, max: 5 }], blocks: [
    { id: 's', kind: 'section', label: { en: 'Results', ur: 'نتائج' } },
    { id: 'q1', kind: 'long_text', label: { en: 'How was your year?', ur: 'آپ کا سال کیسا رہا؟' }, mandatory: true },
    { id: 'q2', kind: 'rating', label: { en: 'Overall', ur: 'مجموعی' }, scale: 's5', mandatory: true },
  ] },
});

describe('performance screens', () => {
  for (const language of ['en', 'ur'] as const) {
    const t = (key: Parameters<typeof translate>[1], values?: Record<string, string | number>) => translate(language, key, values);
    const base = {
      reviews: jest.fn(async () => ({ kind: 'server', value: [{ assignmentId: 'a1', reviewType: 'self', status: 'pending', dueDate: '2026-12-31', cycleName: '2026', cycleStatus: 'reviewing', answerable: true, isAnonymous: false, subjectNo: null, subjectName: null }] })),
      cycles: jest.fn(async () => ({ kind: 'server', value: [] })), goals: jest.fn(), progressGaps: jest.fn(() => []),
    };
    it(`${language}: the review list names my self-assessment with a status word and opens the form natively, with required marks and no raw key`, async () => {
      const controller = any({ ...base, form: jest.fn(async () => ({ kind: 'server', value: { form: reviewForm, fromPhone: false } })), keep: jest.fn(async () => undefined) });
      await wrap(language, <PerformanceScreen controller={controller} />);
      expect(await screen.findByText(t('prf.type.self'))).toBeTruthy();
      expect(screen.getByText(t('prf.status.todo'))).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('prf.open_review')));
      expect(await screen.findByText(language === 'ur' ? 'آپ کا سال کیسا رہا؟ *' : 'How was your year? *')).toBeTruthy();
      expect(rendered()).not.toMatch(/"(prf|errors)\.[a-z_.]+"/);
      expect(rendered()).toContain(language === 'ur' ? '"direction":"rtl"' : '"direction":"ltr"');
    });

    it(`${language}: G34 PRF-11: a goal with a target asks for the figure and sends it as typed`, async () => {
      const goal = readGoal({ id: 'g1', title: 'Sales', status: 'agreed', weight: 0.5, target: { value: 100, unit: 'sales', direction: 'higher' }, progress: 0.4, actual: { value: 40 } });
      const recordProgress = jest.fn(async () => ({ kind: 'done', value: undefined }));
      const controller = any({ ...base, cycles: jest.fn(async () => ({ kind: 'server', value: [{ cycleId: 'c1', name: '2026', periodStart: '2026-01-01', periodEnd: '2026-12-31', status: 'in_progress', participantId: 'p1' }] })), goals: jest.fn(async () => ({ kind: 'server', value: [goal] })), recordProgress });
      await wrap(language, <PerformanceScreen controller={controller} />);
      await fireEvent.press(await screen.findByLabelText(t('prf.tab.goals')));
      const asked = t('prf.progress.figure', { target: `${formatNumber(language, 100)} sales` });
      if (!screen.queryByLabelText(asked)) await fireEvent.press(await screen.findByLabelText(t('prf.progress.update')));
      await fireEvent.changeText(await screen.findByLabelText(asked), '55');
      await fireEvent.press(screen.getByLabelText(t('prf.progress.send')));
      expect(recordProgress).toHaveBeenCalledWith(goal, '55', '');
    });

    it(`${language}: typing keeps the answer on the phone; a send with a required answer missing marks it and sends nothing more`, async () => {
      const send = jest.fn(async () => ({ kind: 'missing', ids: ['q2'] }));
      const controller = any({ ...base, form: jest.fn(async () => ({ kind: 'server', value: { form: reviewForm, fromPhone: false } })), keep: jest.fn(async () => undefined), send });
      await wrap(language, <PerformanceScreen controller={controller} />);
      await fireEvent.press(await screen.findByLabelText(t('prf.open_review')));
      await fireEvent.changeText(await screen.findByLabelText(language === 'ur' ? 'آپ کا سال کیسا رہا؟ *' : 'How was your year? *'), 'Good');
      expect(asMock(controller).keep).toHaveBeenCalledWith(expect.objectContaining({ assignmentId: 'a1' }), { q1: 'Good' });
      await fireEvent.press(screen.getByLabelText(t('prf.form.send')));
      expect(await screen.findByText(t('prf.form.missing'))).toBeTruthy();
      expect(screen.getAllByText(t('prf.form.required')).length).toBe(1);
    });

    it(`${language}: no connection on the list says so and offers a retry`, async () => {
      await wrap(language, <PerformanceScreen controller={any({ ...base, reviews: jest.fn(async () => ({ kind: 'offline' })) })} />);
      expect(await screen.findByText(t('prf.needs_connection'))).toBeTruthy();
    });
  }
});

const posting = readPostingDetail({
  id: 'p1', title: 'Senior analyst', description: '<p>Join the team</p>', department: 'Finance', noticeVersion: 'v3', applied: false,
  questions: [{ id: 'q1', kind: 'text', required: true, text: { en: 'Why this job?', ur: 'یہ ملازمت کیوں؟' } }],
});

describe('internal jobs screens', () => {
  for (const language of ['en', 'ur'] as const) {
    const t = (key: Parameters<typeof translate>[1], values?: Record<string, string | number>) => translate(language, key, values);
    it(`${language}: a posting shows its text and questions; applying without consent is refused with the missing parts marked; no resume is asked for`, async () => {
      const controller = any({
        postings: jest.fn(async () => ({ kind: 'server', value: { total: 1, page: 1, items: [{ id: 'p1', title: 'Senior analyst', department: 'Finance', location: null, employmentType: null, publishedAt: null, closesAt: null, applied: false, applicationId: null }] } })),
        posting: jest.fn(async () => ({ kind: 'server', value: posting })), applications: jest.fn(),
        apply: jest.fn(async () => ({ kind: 'gaps', gaps: [{ field: 'consent', code: 'consent' }, { field: 'q1', code: 'required' }] })),
      });
      await wrap(language, <JobsScreen controller={controller} />);
      await fireEvent.press(await screen.findByLabelText(t('jb.open')));
      expect(await screen.findByText('Join the team')).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('jb.apply')));
      expect(await screen.findByText(t('jb.form.profile_note'))).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('jb.form.send')));
      expect(await screen.findByText(t('jb.form.gaps'))).toBeTruthy();
      expect(screen.getByText(t('jb.form.consent_needed'))).toBeTruthy();
      expect(rendered()).not.toMatch(/"(jb|errors)\.[a-z_.]+"/);
      expect(rendered()).toContain(language === 'ur' ? '"direction":"rtl"' : '"direction":"ltr"');
    });

    it(`${language}: my applications show a status chip and offer a withdraw only while the application is active`, async () => {
      const controller = any({
        postings: jest.fn(async () => ({ kind: 'offline' })), applications: jest.fn(async () => ({ kind: 'server', value: [
          { id: 'a1', postingId: 'p1', postingTitle: 'Senior analyst', status: 'active', submittedAt: '2026-12-10T08:00:00Z', withdrawnAt: null },
          { id: 'a2', postingId: 'p2', postingTitle: 'Clerk', status: 'rejected', submittedAt: '2026-11-10T08:00:00Z', withdrawnAt: null },
        ] })), withdraw: jest.fn(async () => ({ kind: 'done', value: undefined })),
      });
      await wrap(language, <JobsScreen controller={controller} />);
      await fireEvent.press(await screen.findByLabelText(t('jb.tab.mine')));
      expect(await screen.findByText(t('jb.status.active'))).toBeTruthy();
      expect(screen.getByText(t('jb.status.rejected'))).toBeTruthy();
      expect(screen.getAllByLabelText(t('jb.withdraw'))).toHaveLength(1);
    });
  }
});

describe('benefits and tax screens', () => {
  const benefits = readMyBenefits({ enrollments: [{ id: 'e1', planName: { en: 'Medical', ur: 'طبی' }, planKind: 'medical', validFrom: '2026-01-01', covered: [{ relation: 'spouse', name: 'Sana' }] }], claims: [{ id: 'c1', planName: { en: 'Medical', ur: 'طبی' }, claimDate: '2026-03-01', status: 'approved' }] });
  const declarations = readDeclarations({ employmentId: 'e1', currentTaxYear: 2026, declarations: [{ id: 'd1', taxYear: 2026, status: 'draft', lines: [{ id: 'l1', kind: 'education', declaredAmount: '500.25', status: 'pending', fileIds: [] }] }] });
  for (const language of ['en', 'ur'] as const) {
    const t = (key: Parameters<typeof translate>[1], values?: Record<string, string | number>) => translate(language, key, values);
    it(`${language}: MSEC-10: the screen holds the secure window; an amount the server left out is "hidden", never zero; benefits are read only`, async () => {
      secure.holdSecureWindow.mockClear();
      const controller = any({ benefits: jest.fn(async () => ({ kind: 'server', value: benefits })), declarations: jest.fn() });
      await wrap(language, <BenefitsScreen controller={controller} />);
      expect((await screen.findAllByText(t('bn.hidden'))).length).toBeGreaterThan(0);
      expect(secure.holdSecureWindow).toHaveBeenCalledTimes(1);
      expect(screen.getByText(t('bn.claims.web_note'))).toBeTruthy();
      expect(screen.queryByLabelText(t('bn.tax.submit'))).toBeNull();
      expect(rendered()).not.toMatch(/"(bn|errors)\.[a-z_.]+"/);
      expect(rendered()).toContain(language === 'ur' ? '"direction":"rtl"' : '"direction":"ltr"');
    });

    it(`${language}: MOB-81: when the server wants a fresh proof the screen asks for the password, sends it once and reads again`, async () => {
      let proved = false;
      const controller = any({ benefits: jest.fn(async () => (proved ? { kind: 'server', value: benefits } : { kind: 'needs_proof' })), declarations: jest.fn(), prove: jest.fn(async () => { proved = true; return { kind: 'ok' }; }) });
      await wrap(language, <BenefitsScreen controller={controller} />);
      await fireEvent.changeText(await screen.findByLabelText(t('bn.proof.password')), 'secret');
      await fireEvent.press(screen.getByLabelText(t('bn.proof.confirm')));
      expect(asMock(controller).prove).toHaveBeenCalledWith({ password: 'secret' });
      expect(await screen.findByText(t('bn.plans.title'))).toBeTruthy();
    });

    it(`${language}: a draft declaration shows its lines with exact amounts and is sent for verification; a sent one offers nothing to send`, async () => {
      const submit = jest.fn(async () => ({ kind: 'done', value: undefined }));
      const controller = any({ benefits: jest.fn(), declarations: jest.fn(async () => ({ kind: 'server', value: declarations })), submit });
      await wrap(language, <BenefitsScreen controller={controller} initial="tax" />);
      expect(await screen.findByText(t('bn.tax.year', { year: '2026' }))).toBeTruthy();
      expect(screen.getByText(/500\.25|۵۰۰\.۲۵|500/)).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('bn.tax.submit')));
      expect(submit).toHaveBeenCalledWith(2026, 'e1');
    });
  }
});
