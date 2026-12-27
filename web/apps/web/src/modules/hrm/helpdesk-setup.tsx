// Set-up of the helpdesk that the server offered and no page did (slice S1.96, FR-HRM-ERL-05): who works a queue and the standard replies. A member is chosen as an
// employee (R-2920) and shown by the employee who signs in as that user; the server checks every change.
import { useState } from 'react';
import { useMutation, useQueries, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, SelectField, Skeleton, TextAreaField, TextField, useToast, type Option } from '@erp/ui';
import { useText } from '@erp/i18n';
import { employments } from '@erp/generated/api/hrm';
import { employeesApi } from '../../api/employees';
import { helpdeskApi, type CategoryRow, type QueueRow } from '../../api/helpdesk';
import { useShell } from '../../shell/context';
import { EmployeePicker, personName } from '../hr/employee-pickers';
import { HELPDESK_KEY, useHelpdeskFormat, useHelpdeskRefusal } from './helpdesk-parts';

export function QueueMembers({ queue }: { queue: QueueRow }) {
  const { t } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const refusal = useHelpdeskRefusal();
  const client = useQueryClient();
  const [pick, setPick] = useState<Option | null>(null);
  const [problem, setProblem] = useState('');
  const [added, setAdded] = useState(0); // a new picker after each agent, so the last one typed is not left in the box
  const names = useQueries({
    queries: queue.members.map((userId) => ({
      queryKey: [...HELPDESK_KEY, 'member', userId],
      queryFn: async ({ signal }: { signal: AbortSignal }) => (await employeesApi.list({ userId, limit: 1 }, signal)).items[0] ?? null,
      gcTime: 0,
    })),
  });
  const refresh = () => client.invalidateQueries({ queryKey: [...HELPDESK_KEY, 'queues'] });
  const add = useMutation({
    mutationFn: async (employmentId: string) => {
      const found = await employments.get(employmentId);
      if (!found.userRef) return false;
      await helpdeskApi.addMember(queue.id, found.userRef);
      return true;
    },
    onSuccess: async (done) => { if (!done) { setProblem(t('hd.member.noUser')); return; } setProblem(''); setPick(null); setAdded((n) => n + 1); toast.success(t('hd.member.added')); await refresh(); },
    onError: (e) => setProblem(refusal(e)),
  });
  const remove = useMutation({
    mutationFn: (userId: string) => helpdeskApi.removeMember(queue.id, userId),
    onSuccess: async () => { toast.success(t('hd.member.removed')); await refresh(); },
    onError: (e) => setProblem(refusal(e)),
  });
  return (
    <div className="erp-stack">
      {queue.members.length === 0 ? <p className="erp-muted">{t('hd.member.none')}</p> : (
        <ul aria-label={t('hd.member.list')}>{queue.members.map((userId, i) => {
          const q = names[i];
          const row = q?.data;
          const label = q?.isPending ? t('hd.member.loading') : row ? `${personName(row) || row.employeeNo} · ${row.employeeNo}` : t('hd.member.hidden');
          return (
            <li key={userId}><bdi>{label}</bdi>{' '}
              <Button variant="quiet" isDisabled={!writable} aria-label={t('hd.member.removeNamed', { name: label })} onPress={() => remove.mutate(userId)}>{t('hd.member.remove')}</Button></li>);
        })}</ul>)}
      <div className="erp-row">
        <EmployeePicker key={added} label={t('hd.member.add')} mode="employment" value={pick} onChange={setPick} />
        <Button variant="secondary" isDisabled={!writable || !pick} isPending={add.isPending} onPress={() => pick && add.mutate(pick.id)}>{t('hd.member.addButton')}</Button>
      </div>
      {problem && <Banner tone="danger" title={problem}>{null}</Banner>}
    </div>
  );
}

export function StandardReplies({ company, categories }: { company: string; categories: CategoryRow[] }) {
  const { t } = useText();
  const f = useHelpdeskFormat();
  const refusal = useHelpdeskRefusal();
  const { writable } = useShell();
  const toast = useToast();
  const client = useQueryClient();
  const [making, setMaking] = useState(false);
  const list = useQuery({ queryKey: [...HELPDESK_KEY, 'canned'], queryFn: ({ signal }) => helpdeskApi.canned(undefined, signal) });
  const retire = useMutation({
    mutationFn: (id: string) => helpdeskApi.retireCanned(id),
    onSuccess: async () => { toast.success(t('hd.canned.retired')); await client.invalidateQueries({ queryKey: [...HELPDESK_KEY, 'canned'] }); },
    onError: (e) => toast.error(refusal(e)),
  });
  return (
    <section className="erp-stack" aria-label={t('hd.canned.title')}>
      <h2>{t('hd.canned.title')}</h2>
      <div><Button variant="primary" isDisabled={!writable || !company} onPress={() => setMaking(true)}>{t('hd.canned.new')}</Button></div>
      {list.isPending && <Skeleton lines={3} />}
      {list.isError && <ErrorPanel title={t('hd.loadError')} message={refusal(list.error)} />}
      {list.data && (list.data.length === 0 ? <EmptyState title={t('hd.canned.empty')} /> : (
        <ul className="erp-stack">{list.data.map((c) => (
          <li key={c.id}><strong><bdi>{f.name(c.title) || c.code}</bdi></strong>
            <p dir="auto" style={{ whiteSpace: 'pre-wrap' }}>{f.name(c.body)}</p>
            <Button variant="quiet" isDisabled={!writable} aria-label={t('hd.canned.retireNamed', { name: f.name(c.title) || c.code })} onPress={() => retire.mutate(c.id)}>{t('hd.setup.retire')}</Button></li>))}</ul>))}
      {making && <NewReply company={company} categories={categories} onClose={() => setMaking(false)} />}
    </section>
  );
}

function NewReply({ company, categories, onClose }: { company: string; categories: CategoryRow[]; onClose: () => void }) {
  const { t } = useText();
  const f = useHelpdeskFormat();
  const refusal = useHelpdeskRefusal();
  const client = useQueryClient();
  const [code, setCode] = useState('');
  const [titleEn, setTitleEn] = useState('');
  const [titleUr, setTitleUr] = useState('');
  const [bodyEn, setBodyEn] = useState('');
  const [bodyUr, setBodyUr] = useState('');
  const [categoryId, setCategoryId] = useState('');
  const both = (en: string, ur: string) => ({ en: en.trim(), ...(ur.trim() ? { ur: ur.trim() } : {}) });
  const save = useMutation({
    mutationFn: () => helpdeskApi.createCanned({ companyId: company, code: code.trim(), title: both(titleEn, titleUr), body: both(bodyEn, bodyUr), categoryId: categoryId || null }),
    onSuccess: async () => { await client.invalidateQueries({ queryKey: [...HELPDESK_KEY, 'canned'] }); onClose(); },
  });
  return (
    <Dialog title={t('hd.canned.new')} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={(close) => (<><Button variant="quiet" onPress={close}>{t('hd.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} isDisabled={code.trim() === '' || titleEn.trim() === '' || bodyEn.trim() === ''} onPress={() => save.mutate()}>{t('hd.save')}</Button></>)}>
      {save.isError && <Banner tone="danger" title={refusal(save.error)}>{null}</Banner>}
      <TextField label={t('hd.setup.code')} isRequired value={code} onChange={setCode} maxLength={60} />
      <TextField label={t('hd.canned.titleEn')} isRequired value={titleEn} onChange={setTitleEn} maxLength={200} />
      <TextField label={t('hd.canned.titleUr')} value={titleUr} onChange={setTitleUr} maxLength={200} />
      <TextAreaField label={t('hd.canned.bodyEn')} isRequired value={bodyEn} onChange={setBodyEn} maxLength={20000} />
      <TextAreaField label={t('hd.canned.bodyUr')} value={bodyUr} onChange={setBodyUr} maxLength={20000} />
      <SelectField label={t('hd.canned.category')} options={[{ id: '', label: t('hd.canned.anyCategory') }, ...categories.filter((c) => c.status === 'active').map((c) => ({ id: c.id, label: f.name(c.name) || c.code }))]} value={categoryId} onChange={setCategoryId} />
    </Dialog>
  );
}
