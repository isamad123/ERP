// Task types, templates and the configuration package (slice S1.67c Build item 17; FR-HRM-TFA-05, -07, -08, -65, -66): the lists with each one's version, a change as the next
// version, retiring, and the package of a company's active types and templates: exported as a file, and imported with a preview of what it would add before anything is written.
import { useRef, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Download, Upload } from 'lucide-react';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, Tabs, useToast } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { taskSetupApi, type SetupPlan, type TaskTemplate, type TaskType } from '../../api/tasks';
import { useShell } from '../../shell/context';
import { useCompanyChoice } from './live-parts';
import { TemplateDialog, TypeDialog } from './task-setup-forms';
import { parsePackage, textOf } from './tasks-model';
import { isDenied, TASKS_KEY, useRefusal, useWhen } from './tasks-parts';
import './tasks-messages';

function Package({ company }: { company: string }) {
  const { t } = useText();
  const { writable } = useShell();
  const { numbers } = useLocaleSettings();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const input = useRef<HTMLInputElement>(null);
  const [pkg, setPkg] = useState<Record<string, unknown> | null>(null);
  const [fileProblem, setFileProblem] = useState<string | null>(null);
  const [plan, setPlan] = useState<SetupPlan | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const exported = useMutation({
    mutationFn: async () => {
      const data = await taskSetupApi.export(company);
      const url = URL.createObjectURL(new Blob([JSON.stringify(data, null, 2)], { type: 'application/json' }));
      const link = document.createElement('a');
      link.href = url;
      link.download = 'task-setup.json';
      document.body.appendChild(link);
      link.click();
      link.remove();
      URL.revokeObjectURL(url);
    },
    onSuccess: () => toast.success(t('tf.setup.package.exported')),
    onError: (e) => setProblem(refusal(e)),
  });
  const preview = useMutation({ mutationFn: (p: Record<string, unknown>) => taskSetupApi.import(company, p, true), onSuccess: (a) => { setPlan(a); setProblem(null); }, onError: (e) => { setPlan(null); setProblem(refusal(e)); } });
  const apply = useMutation({
    mutationFn: () => taskSetupApi.import(company, pkg, false),
    onSuccess: async () => { toast.success(t('tf.setup.package.imported')); setPkg(null); setPlan(null); await queryClient.invalidateQueries({ queryKey: TASKS_KEY }); },
    onError: (e) => setProblem(refusal(e)),
  });
  const pick = async (file: File | undefined) => {
    setPlan(null); setProblem(null); setPkg(null);
    if (!file) return;
    const parsed = parsePackage(await file.text());
    if (parsed.problem) { setFileProblem(t(`tf.setup.package.problem.${parsed.problem}` as MessageKey)); return; }
    setFileProblem(null); setPkg(parsed.value);
    if (parsed.value) preview.mutate(parsed.value);
  };
  const count = (list: string[]) => formatInteger(list.length, numbers);
  return (
    <div className="erp-stack">
      <p>{t('tf.setup.package.intro')}</p>
      {problem && <Banner tone="danger" title={problem}>{null}</Banner>}
      <div className="erp-row erp-wrap">
        <Button variant="secondary" icon={<Download size={16} aria-hidden="true" />} isPending={exported.isPending} onPress={() => exported.mutate()}>{t('tf.setup.package.export')}</Button>
        <input ref={input} type="file" accept="application/json,.json" hidden aria-hidden="true" tabIndex={-1} data-testid="package-input" onChange={(e) => { void pick(e.target.files?.[0]); e.target.value = ''; }} />
        <Button variant="secondary" icon={<Upload size={16} aria-hidden="true" />} isDisabled={!writable} onPress={() => input.current?.click()}>{t('tf.setup.package.choose')}</Button>
      </div>
      {fileProblem && <p role="alert">{fileProblem}</p>}
      {preview.isPending && <Skeleton lines={2} />}
      {plan && (
        <section className="erp-stack" aria-label={t('tf.setup.package.plan')} aria-live="polite">
          <h3>{t('tf.setup.package.plan')}</h3>
          <ul>
            <li>{t('tf.setup.package.plan.newTypes', { n: count(plan.plan.newTypes), codes: plan.plan.newTypes.join(', ') })}</li>
            <li>{t('tf.setup.package.plan.typeVersions', { n: count(plan.plan.newTypeVersions), codes: plan.plan.newTypeVersions.join(', ') })}</li>
            <li>{t('tf.setup.package.plan.newTemplates', { n: count(plan.plan.newTemplates), codes: plan.plan.newTemplates.join(', ') })}</li>
            <li>{t('tf.setup.package.plan.templateVersions', { n: count(plan.plan.newTemplateVersions), codes: plan.plan.newTemplateVersions.join(', ') })}</li>
          </ul>
          <p className="erp-muted">{t('tf.setup.package.plan.note')}</p>
          <div><Button variant="primary" isPending={apply.isPending} isDisabled={!writable} onPress={() => apply.mutate()}>{t('tf.setup.package.apply')}</Button></div>
        </section>)}
    </div>
  );
}

export default function TaskSetupScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const when = useWhen();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const toast = useToast();
  useDocumentTitle(t('tf.setup.title'));
  const { company, setCompany, options } = useCompanyChoice();
  const [showRetired, setShowRetired] = useState(false);
  const [type, setType] = useState<TaskType | null | 'new'>(null);
  const [template, setTemplate] = useState<TaskTemplate | null | 'new'>(null);
  const mayTypes = can('hrm.task_types.manage');
  const mayTemplates = can('hrm.task_templates.manage');
  const types = useQuery({ queryKey: [...TASKS_KEY, 'types', company, showRetired], queryFn: ({ signal }) => taskSetupApi.types(company, showRetired, signal), enabled: (mayTypes || mayTemplates) && !!company, retry: false });
  const templates = useQuery({ queryKey: [...TASKS_KEY, 'templates', company, showRetired], queryFn: ({ signal }) => taskSetupApi.templates(company, showRetired, signal), enabled: mayTemplates && !!company, retry: false });
  const retireType = useMutation({ mutationFn: (x: TaskType) => taskSetupApi.retireType(x.id, x.rowVersion), onSuccess: async () => { toast.success(t('tf.setup.retired')); await queryClient.invalidateQueries({ queryKey: TASKS_KEY }); }, onError: (e) => toast.error(refusal(e)) });
  const retireTemplate = useMutation({ mutationFn: (x: TaskTemplate) => taskSetupApi.retireTemplate(x.id, x.rowVersion), onSuccess: async () => { toast.success(t('tf.setup.retired')); await queryClient.invalidateQueries({ queryKey: TASKS_KEY }); }, onError: (e) => toast.error(refusal(e)) });
  if (!mayTypes && !mayTemplates) return <div className="erp-page"><PageHeader title={t('tf.setup.title')} /><EmptyState title={t('tf.setup.denied')} /></div>;
  const status = (s: string) => t(`tf.setup.status.${s}` as MessageKey);
  const typesView = (
    <div className="erp-stack">
      {mayTypes && <div><Button variant="primary" isDisabled={!writable} onPress={() => setType('new')}>{t('tf.setup.type.new')}</Button></div>}
      {types.isPending && <Skeleton lines={4} />}
      {types.isError && <ErrorPanel title={t('tf.loadError')} message={isDenied(types.error) ? t('tf.setup.denied') : refusal(types.error)} />}
      {types.data && types.data.length === 0 && <EmptyState title={t('tf.setup.types.empty')} />}
      {types.data && types.data.length > 0 && (
        <ScrollRegion label={t('tf.setup.types.region')}>
          <table className="erp-table" aria-label={t('tf.setup.types.region')}>
            <thead><tr><th scope="col">{t('tf.setup.code')}</th><th scope="col">{t('tf.setup.name')}</th><th scope="col">{t('tf.setup.version')}</th><th scope="col">{t('tf.col.status')}</th><th scope="col">{t('tf.setup.actions')}</th></tr></thead>
            <tbody>{types.data.map((x) => (
              <tr key={x.id}>
                <th scope="row"><bdi>{x.code}</bdi></th><td><bdi>{textOf(x.name, when.lang)}</bdi>{x.fieldDuty && <> · {t('tf.setup.fieldDuty.short')}</>}</td><td>{x.versionNo}</td><td>{status(x.status)}</td>
                <td>{mayTypes && x.status === 'active' && (<div className="erp-row erp-wrap">
                  <Button variant="secondary" isDisabled={!writable} onPress={() => setType(x)}>{t('tf.setup.change')}<span className="erp-visually-hidden"> <bdi>{x.code}</bdi></span></Button>
                  <Button variant="quiet" isDisabled={!writable} isPending={retireType.isPending} onPress={() => retireType.mutate(x)}>{t('tf.setup.retire')}<span className="erp-visually-hidden"> <bdi>{x.code}</bdi></span></Button>
                </div>)}</td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>)}
    </div>);
  const templatesView = (
    <div className="erp-stack">
      {mayTemplates && <div><Button variant="primary" isDisabled={!writable || (types.data ?? []).length === 0} onPress={() => setTemplate('new')}>{t('tf.setup.template.new')}</Button></div>}
      {templates.isPending && mayTemplates && <Skeleton lines={4} />}
      {templates.isError && <ErrorPanel title={t('tf.loadError')} message={refusal(templates.error)} />}
      {templates.data && templates.data.length === 0 && <EmptyState title={t('tf.setup.templates.empty')} />}
      {templates.data && templates.data.length > 0 && (
        <ScrollRegion label={t('tf.setup.templates.region')}>
          <table className="erp-table" aria-label={t('tf.setup.templates.region')}>
            <thead><tr><th scope="col">{t('tf.setup.code')}</th><th scope="col">{t('tf.setup.name')}</th><th scope="col">{t('tf.form.type')}</th><th scope="col">{t('tf.setup.version')}</th><th scope="col">{t('tf.col.status')}</th><th scope="col">{t('tf.setup.actions')}</th></tr></thead>
            <tbody>{templates.data.map((x) => (
              <tr key={x.id}>
                <th scope="row"><bdi>{x.code}</bdi></th><td><bdi>{textOf(x.name, when.lang)}</bdi></td><td><bdi>{x.typeCode}</bdi></td><td>{x.versionNo}</td><td>{status(x.status)}</td>
                <td>{x.status === 'active' && (<div className="erp-row erp-wrap">
                  <Button variant="secondary" isDisabled={!writable} onPress={() => setTemplate(x)}>{t('tf.setup.change')}<span className="erp-visually-hidden"> <bdi>{x.code}</bdi></span></Button>
                  <Button variant="quiet" isDisabled={!writable} isPending={retireTemplate.isPending} onPress={() => retireTemplate.mutate(x)}>{t('tf.setup.retire')}<span className="erp-visually-hidden"> <bdi>{x.code}</bdi></span></Button>
                </div>)}</td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>)}
    </div>);
  return (
    <div className="erp-page">
      <PageHeader title={t('tf.setup.title')} description={t('tf.setup.description')} />
      <div className="erp-row erp-wrap">
        {options.length > 1 && <SelectField label={t('tf.filter.company')} options={options} value={company} onChange={setCompany} />}
        <SelectField label={t('tf.setup.show')} value={showRetired ? 'all' : 'active'} onChange={(v) => setShowRetired(v === 'all')} options={[{ id: 'active', label: t('tf.setup.show.active') }, { id: 'all', label: t('tf.setup.show.all') }]} />
      </div>
      <Tabs label={t('tf.setup.sections')} tabs={[
        ...(mayTypes ? [{ id: 'types', title: t('tf.setup.tab.types'), content: typesView }] : []),
        ...(mayTemplates ? [{ id: 'templates', title: t('tf.setup.tab.templates'), content: templatesView }] : []),
        ...(mayTypes ? [{ id: 'package', title: t('tf.setup.tab.package'), content: <Package company={company} /> }] : []),
      ]} />
      {type !== null && <TypeDialog company={company} current={type === 'new' ? null : type} onClose={() => setType(null)} />}
      {template !== null && <TemplateDialog company={company} types={types.data?.filter((x) => x.status === 'active') ?? []} current={template === 'new' ? null : template} onClose={() => setTemplate(null)} />}
    </div>
  );
}
