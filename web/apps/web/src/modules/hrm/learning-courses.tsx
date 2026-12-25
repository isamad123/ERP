// Courses (slice S1.50a; FR-HRM-LND-01, LND-05): `/learning/courses` the list HR keeps the catalogue from, and `/new` and `/:id` the form. The generic engine cannot edit the two code lists
// (prerequisites and competencies), so this is a small form of its own over the generated course endpoints. Codes are typed separated by commas.
import { useMemo, useState } from 'react';
import { Route, Routes, useNavigate, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton, SwitchField, TextAreaField, TextField, useToast } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { learningApi, type CourseRow } from '../../api/learning';
import { companyName, useShell } from '../../shell/context';
import { DELIVERIES, checkCourse, courseBody, courseDraftOf, emptyCourse, nameIn, type CourseDraft } from './learning-model';
import { Cost, LEARNING, StatusActive, isForbidden, isMissing, useLearningRefusal, useNumber } from './learning-parts';
import './learning.css';
import './learning-messages';

export default function CoursesScreen() {
  return (
    <Routes>
      <Route index element={<CourseList />} />
      <Route path="new" element={<CourseFormScreen />} />
      <Route path=":id" element={<CourseFormScreen />} />
    </Routes>
  );
}

function CourseList() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale } = useLocaleSettings();
  const navigate = useNavigate();
  const number = useNumber();
  const refusal = useLearningRefusal();
  useDocumentTitle(t('nav.courses'));
  const allowed = can('hrm.courses.read');
  const list = useQuery({ queryKey: ['hrm', 'learning', 'courses'], queryFn: ({ signal }) => learningApi.courses(signal), enabled: allowed });
  const create = writable && can('hrm.courses.create') ? <Button variant="primary" onPress={() => { void navigate(`${LEARNING}/courses/new`); }}>{t('lrn.courses.new')}</Button> : undefined;
  const heading = <PageHeader title={t('nav.courses')} description={t('lrn.courses.description')} actions={create} />;
  if (!allowed) return <div className="erp-page">{heading}<EmptyState title={t('lrn.denied')}>{t('lrn.denied.body')}</EmptyState></div>;
  return (
    <div className="erp-page">
      {heading}
      <div className="erp-stack">
        {list.isPending && <Skeleton lines={6} />}
        {list.isError && (isForbidden(list.error) ? <EmptyState title={t('lrn.denied')}>{t('lrn.denied.body')}</EmptyState>
          : <ErrorPanel title={t('lrn.courses.error')} message={refusal(list.error)} action={<Button onPress={() => { void list.refetch(); }}>{t('lrn.retry')}</Button>} />)}
        {list.data && list.data.length === 0 && <EmptyState title={t('lrn.courses.empty')}>{t('lrn.courses.empty.body')}</EmptyState>}
        {list.data && list.data.length > 0 && (
          <ScrollRegion label={t('nav.courses')}>
            <table className="erp-table erp-lrn-table">
              <caption className="erp-visually-hidden">{t('nav.courses')}</caption>
              <thead><tr>
                <th scope="col">{t('lrn.field.code')}</th><th scope="col">{t('lrn.field.name')}</th><th scope="col">{t('lrn.field.delivery')}</th><th scope="col">{t('lrn.field.provider')}</th>
                <th scope="col">{t('lrn.field.duration')}</th><th scope="col">{t('lrn.field.cost')}</th><th scope="col">{t('lrn.field.status')}</th>
              </tr></thead>
              <tbody>
                {list.data.map((c) => (
                  <tr key={c.id}>
                    <th scope="row"><Link href={`${LEARNING}/courses/${c.id}`}><bdi>{c.code}</bdi></Link></th>
                    <td>{nameIn(c.nameI18n, locale)}</td>
                    <td>{t(`lrn.delivery.${c.delivery}` as MessageKey)}</td>
                    <td>{c.provider ? <bdi>{c.provider}</bdi> : ''}</td>
                    <td>{c.durationHours ? t('lrn.hours', { hours: number(c.durationHours) }) : ''}</td>
                    <td><Cost value={c.costPerParticipant} currency={c.currencyCode} /></td>
                    <td><StatusActive active={c.isActive} /></td>
                  </tr>))}
              </tbody>
            </table>
          </ScrollRegion>)}
      </div>
    </div>
  );
}

function CourseFormScreen() {
  const { id } = useParams();
  const { t } = useText();
  const { can } = useShell();
  const navigate = useNavigate();
  const refusal = useLearningRefusal();
  const allowed = can('hrm.courses.read');
  useDocumentTitle(id ? t('lrn.courses.editTitle') : t('lrn.courses.newTitle'));
  const back = <Button variant="quiet" onPress={() => { void navigate(`${LEARNING}/courses`); }}>{t('lrn.courses.back')}</Button>;
  const heading = <PageHeader title={id ? t('lrn.courses.editTitle') : t('lrn.courses.newTitle')} description={t('lrn.courses.form.description')} actions={back} />;
  const existing = useQuery({ queryKey: ['hrm', 'learning', 'course', id ?? ''], queryFn: ({ signal }) => learningApi.course(id as string, signal), enabled: allowed && !!id });
  if (!allowed || (!id && !can('hrm.courses.create'))) return <div className="erp-page">{heading}<EmptyState title={t('lrn.denied')}>{t('lrn.denied.body')}</EmptyState></div>;
  if (id && existing.isPending) return <div className="erp-page">{heading}<Skeleton lines={8} /></div>;
  if (id && existing.isError) {
    return (
      <div className="erp-page">{heading}
        {isMissing(existing.error) ? <EmptyState title={t('lrn.courses.gone')}>{t('lrn.courses.gone.body')}</EmptyState>
          : <ErrorPanel title={t('lrn.courses.error')} message={refusal(existing.error)} action={<Button onPress={() => { void existing.refetch(); }}>{t('lrn.retry')}</Button>} />}
      </div>);
  }
  return <div className="erp-page">{heading}<CourseForm course={existing.data} /></div>;
}

function CourseForm({ course }: { course: CourseRow | undefined }) {
  const { t } = useText();
  const { me, can, writable, activeCompany } = useShell();
  const { locale } = useLocaleSettings();
  const navigate = useNavigate();
  const toast = useToast();
  const refusal = useLearningRefusal();
  const queryClient = useQueryClient();
  const companies = useMemo(() => me.companies.map((c) => ({ id: c.id, label: companyName(c, locale), detail: c.code })), [me.companies, locale]);
  const [draft, setDraft] = useState<CourseDraft>(() => (course ? courseDraftOf(course) : emptyCourse(activeCompany?.id ?? me.defaultCompanyId ?? companies[0]?.id ?? '')));
  const [tried, setTried] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const patch = (change: Partial<CourseDraft>) => setDraft((d) => ({ ...d, ...change }));
  const errors = tried ? checkCourse(draft) : {};
  const say = (key: string | undefined) => (key ? t(key as MessageKey) : null);
  const canSave = writable && can(course ? 'hrm.courses.update' : 'hrm.courses.create');
  const save = useMutation({
    mutationFn: () => (course ? learningApi.updateCourse(course.id, courseBody(draft, course.rowVersion)) : learningApi.createCourse(courseBody(draft))),
    onSuccess: async () => {
      toast.success(course ? t('lrn.courses.saved', { code: draft.code }) : t('lrn.courses.created', { code: draft.code }));
      await queryClient.invalidateQueries({ queryKey: ['hrm', 'learning'] });
      void navigate(`${LEARNING}/courses`);
    },
    onError: (e) => setMessage(refusal(e)),
  });
  const submit = () => {
    setTried(true);
    if (Object.keys(checkCourse(draft)).length > 0) { setMessage(t('lrn.fix')); return; }
    setMessage(null);
    save.mutate();
  };
  return (
    <div className="erp-lrn-form">
      {message && <Banner tone="danger" title={message}>{null}</Banner>}
      {course && <p className="erp-muted">{t('lrn.courses.lockedHelp')}</p>}
      <div className="erp-lrn-fields">
        <SelectField label={t('lrn.field.company')} isRequired isDisabled={!!course} value={draft.companyId} onChange={(v) => patch({ companyId: v })} options={companies} error={say(errors.company)} />
        <TextField label={t('lrn.field.code')} isRequired isCode maxLength={40} isDisabled={!!course} value={draft.code} onChange={(v) => patch({ code: v })} error={say(errors.code)} />
        <TextField label={t('lrn.courses.nameEn')} isRequired maxLength={200} value={draft.nameEn} onChange={(v) => patch({ nameEn: v })} error={say(errors.name)} />
        <TextField label={t('lrn.courses.nameUr')} maxLength={200} value={draft.nameUr} onChange={(v) => patch({ nameUr: v })} />
        <SelectField label={t('lrn.field.delivery')} isRequired value={draft.delivery} onChange={(v) => patch({ delivery: v })} error={say(errors.delivery)}
          options={DELIVERIES.map((d) => ({ id: d, label: t(`lrn.delivery.${d}` as MessageKey) }))} />
        <TextField label={t('lrn.field.provider')} maxLength={200} value={draft.provider} onChange={(v) => patch({ provider: v })} />
        <TextField label={t('lrn.courses.duration')} isCode inputMode="numeric" value={draft.durationHours} onChange={(v) => patch({ durationHours: v })} error={say(errors.duration)} />
        <TextField label={t('lrn.courses.cost')} isCode inputMode="numeric" value={draft.cost} onChange={(v) => patch({ cost: v })} error={say(errors.cost)} />
        <TextField label={t('lrn.courses.currency')} help={t('lrn.courses.currency.help')} isCode maxLength={3} value={draft.currencyCode} onChange={(v) => patch({ currencyCode: v.toUpperCase() })} error={say(errors.currency)} />
        <TextField label={t('lrn.field.certification')} help={t('lrn.courses.certification.help')} maxLength={200} value={draft.awards} onChange={(v) => patch({ awards: v })} />
        <TextField label={t('lrn.courses.validMonths')} isCode inputMode="numeric" value={draft.validMonths} onChange={(v) => patch({ validMonths: v })} error={say(errors.months)} />
        <div className="erp-lrn-wide"><TextField label={t('lrn.courses.url')} help={t('lrn.courses.url.help')} type="url" value={draft.url} onChange={(v) => patch({ url: v })} error={say(errors.url)} /></div>
        <div className="erp-lrn-wide"><TextField label={t('lrn.field.prerequisites')} help={t('lrn.courses.codes.help')} isCode value={draft.prerequisites} onChange={(v) => patch({ prerequisites: v })} /></div>
        <div className="erp-lrn-wide"><TextField label={t('lrn.field.competencies')} help={t('lrn.courses.codes.help')} isCode value={draft.competencies} onChange={(v) => patch({ competencies: v })} /></div>
        <div className="erp-lrn-wide"><TextAreaField label={t('lrn.courses.descriptionEn')} maxLength={2000} value={draft.descriptionEn} onChange={(v) => patch({ descriptionEn: v })} /></div>
        <div className="erp-lrn-wide"><TextAreaField label={t('lrn.courses.descriptionUr')} maxLength={2000} value={draft.descriptionUr} onChange={(v) => patch({ descriptionUr: v })} /></div>
        <SwitchField label={t('lrn.courses.active')} isSelected={draft.isActive} onChange={(v) => patch({ isActive: v })} />
      </div>
      <div className="erp-row erp-wrap">
        <Button variant="primary" isDisabled={!canSave} isPending={save.isPending} onPress={submit}>{t('lrn.save')}</Button>
        <Button variant="quiet" onPress={() => { void navigate(`${LEARNING}/courses`); }}>{t('lrn.cancel')}</Button>
      </div>
    </div>
  );
}
