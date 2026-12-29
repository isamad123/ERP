// Critical roles and succession (slice S1.73e over S1.73d; FR-HRM-WFP-02): `/planning/succession`. Each critical role shows who holds it, the named successors with their readiness and the risk that it
// falls vacant, with the reasons. Naming and withdrawing need the manage permission; the readiness codes are the customer's own list.
import { everyPage } from '../../api/every-page';
import { useEffect, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, ScrollRegion, SelectField, StatusChip, SwitchField, TextAreaField, TextField, useToast, type Option } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { criticalRoles, type CriticalRole } from '@erp/generated/api/hrm';
import { talentApi, type CriticalRoleView } from '../../api/talent';
import { optionListsApi } from '../../api/config';
import { positionsApi } from '../../api/positions';
import { useShell } from '../../shell/context';
import { keepOr, Meanwhile, useAnswerWords, useChange } from '../../app/answer';
import { IsoDateField, nameOf } from '../hr/employee-pickers';
import { Frame, Loaded, PersonPicker, useDay, useFieldErrors, useRefusal, who } from './talent-parts';

const KEY = ['hrm', 'talent', 'succession'];
const LIST = 'hrm.succession_readiness';

/** The customer's readiness ratings with their labels, for those who may read option lists; null otherwise (the code is then typed and the server checks it). */
function useReadiness(): { id: string; label: string }[] | null {
  const { can } = useShell();
  const { locale } = useLocaleSettings();
  const list = useQuery({
    queryKey: ['hrm', 'talent', 'readiness'], enabled: can('cfg.option_lists.read'), retry: false,
    queryFn: async () => {
      const found = (await optionListsApi.list()).items.find((l) => l.code === LIST);
      return found ? (await optionListsApi.get(found.id)).items.filter((i) => i.isActive) : [];
    },
  });
  return list.data && list.data.length > 0 ? list.data.map((i) => ({ id: i.code, label: nameOf(i.label, locale === 'ur' ? 'ur' : 'en', i.code) })) : null;
}

export default function SuccessionScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const allowed = can('hrm.succession_candidates.read');
  const [adding, setAdding] = useState(false);
  const [editing, setEditing] = useState<string | null>(null);
  const change = writable && can('hrm.critical_roles.update') && can('hrm.critical_roles.read');
  // The overview leaves out roles no longer followed, so they are read apart: otherwise nobody could take one up again.
  const off = useQuery({ queryKey: [...KEY, 'off'], enabled: allowed && change, queryFn: () => everyPage((page) => criticalRoles.list({ isActive: false, ...page })) });
  const data = useQuery({ queryKey: KEY, queryFn: ({ signal }) => talentApi.succession(signal), enabled: allowed });
  const readiness = useReadiness();
  return (
    <Frame name="nav.succession" intro="tal.sc.description" allowed={allowed}
      actions={writable && can('hrm.critical_roles.create') ? <Button variant="primary" onPress={() => setAdding(true)}>{t('tal.sc.role.add')}</Button> : null}>
      <Loaded query={data}>{(answer) => (answer.items.length === 0 ? <EmptyState title={t('tal.sc.empty')}>{t('tal.sc.empty.body')}</EmptyState>
        : <ul className="erp-tal-cards">{answer.items.map((r) => <Role key={r.id} role={r} readiness={readiness} {...(change ? { onChange: () => setEditing(r.id) } : {})} />)}</ul>)}</Loaded>
      {off.data && off.data.length > 0 && <section className="erp-stack" aria-labelledby="sc-off"><h2 id="sc-off" className="erp-h2">{t('tal.sc.off')}</h2>
        <div className="erp-row erp-wrap">{off.data.map((r) => <Button key={r.id} aria-label={t('tal.sc.changeOf', { role: r.code })} onPress={() => setEditing(r.id)}><bdi>{r.code}</bdi></Button>)}</div></section>}
      {editing && <EditRole key={editing} id={editing} onClose={() => setEditing(null)} />}
      {adding && <RoleDialog onClose={() => setAdding(false)} />}
    </Frame>
  );
}

function Role({ role, readiness, onChange }: { role: CriticalRoleView; readiness: { id: string; label: string }[] | null; onChange?: () => void }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const day = useDay();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const [naming, setNaming] = useState(false);
  const manage = writable && can('hrm.succession_candidates.manage');
  const withdraw = useMutation({
    mutationFn: (id: string) => talentApi.withdrawSuccessor(id),
    onSuccess: async () => { toast.success(t('tal.saved')); await client.invalidateQueries({ queryKey: KEY }); },
  });
  const title = `${role.code} ${role.positionTitle ?? role.positionCode ?? ''}`.trim();
  const label = (code: string) => readiness?.find((x) => x.id === code)?.label ?? code;
  return (
    <li className="erp-card erp-tal-card">
      <h2><bdi>{title}</bdi></h2>
      {role.rationale && <p className="erp-tal-text" dir="auto">{role.rationale}</p>}
      <p>{role.holders.length === 0 ? t('tal.sc.vacant') : t('tal.sc.holders', { names: role.holders.map((h) => (h.onNotice ? t('tal.sc.onNotice', { person: who(h) }) : who(h))).join('، ') })}</p>
      <p className="erp-row erp-wrap">
        {role.vacancyRisk.length === 0 ? <StatusChip status="approved" label={t('tal.sc.noRisk')} /> : role.vacancyRisk.map((r) => <StatusChip key={r} status="blocked" label={t(`tal.sc.risk.${r}` as MessageKey)} />)}
      </p>
      {withdraw.isError && <Banner tone="danger" title={refusal(withdraw.error)}>{null}</Banner>}
      {role.successors.length === 0 ? <p className="erp-muted">{t('tal.sc.noSuccessors')}</p> : (
        <ScrollRegion label={t('tal.sc.successorsOf', { role: title })}>
          <table className="erp-table erp-tal-table">
            <caption className="erp-visually-hidden">{t('tal.sc.successorsOf', { role: title })}</caption>
            <thead><tr><th scope="col">{t('tal.employee')}</th><th scope="col">{t('tal.sc.readiness')}</th><th scope="col">{t('tal.sc.reviewed')}</th><th scope="col">{t('tal.note')}</th><th scope="col"><span className="erp-visually-hidden">{t('tal.actions')}</span></th></tr></thead>
            <tbody>
              {role.successors.map((s) => (
                <tr key={s.id}>
                  <th scope="row"><bdi>{who(s)}</bdi></th>
                  <td><bdi>{label(s.readiness)}</bdi>{s.ready ? ` (${t('tal.sc.ready')})` : ''}</td>
                  <td>{day(s.reviewedOn)}</td>
                  <td dir="auto">{s.note ?? ''}</td>
                  <td>{manage && <Button aria-label={t('tal.sc.withdrawFor', { person: who(s), role: title })} onPress={() => withdraw.mutate(s.id)}>{t('tal.sc.withdraw')}</Button>}</td>
                </tr>))}
            </tbody>
          </table>
        </ScrollRegion>)}
      {(manage || onChange) && <div className="erp-row erp-wrap">
        {manage && <Button aria-label={t('tal.sc.nameFor', { role: title })} onPress={() => setNaming(true)}>{t('tal.sc.name')}</Button>}
        {onChange && <Button aria-label={t('tal.sc.changeOf', { role: title })} onPress={onChange}>{t('tal.sc.change')}</Button>}
      </div>}
      {naming && <NameDialog role={role} title={title} readiness={readiness} onClose={() => setNaming(false)} />}
    </li>
  );
}

function NameDialog({ role, title, readiness, onClose }: { role: CriticalRoleView; title: string; readiness: { id: string; label: string }[] | null; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const fieldErrors = useFieldErrors();
  const client = useQueryClient();
  const [person, setPerson] = useState<Option | null>(null);
  const [code, setCode] = useState('');
  const [date, setDate] = useState('');
  const [note, setNote] = useState('');
  const save = useMutation({
    mutationFn: () => talentApi.nameSuccessor({ criticalRoleId: role.id, employmentId: person?.id ?? '', readiness: code.trim(), note: note.trim() || null, reviewedOn: date }),
    onSuccess: async () => { toast.success(t('tal.saved')); await client.invalidateQueries({ queryKey: KEY }); onClose(); },
  });
  const errors = save.isError ? fieldErrors(save.error) : {};
  return (
    <Dialog title={t('tal.sc.nameFor', { role: title })} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('tal.cancel')}</Button>
        <Button variant="primary" isDisabled={!person || !code.trim() || !date} isPending={save.isPending} onPress={() => save.mutate()}>{t('tal.save')}</Button>
      </>}>
      <div className="erp-tal-form">
        {save.isError && Object.keys(errors).length === 0 && <Banner tone="danger" title={refusal(save.error)}>{null}</Banner>}
        <PersonPicker label={t('tal.employee')} from="employees" value={person} onChange={setPerson} isRequired {...(errors.employmentId ? { error: errors.employmentId } : {})} />
        {readiness
          ? <SelectField label={t('tal.sc.readiness')} isRequired value={code || null} onChange={setCode} options={readiness} {...(errors.readiness ? { error: errors.readiness } : {})} />
          : <TextField label={t('tal.sc.readiness')} help={t('tal.sc.readiness.help')} isRequired value={code} onChange={setCode} isCode {...(errors.readiness ? { error: errors.readiness } : {})} />}
        <IsoDateField label={t('tal.sc.reviewed')} value={date} onChange={setDate} isRequired />
        <TextAreaField label={t('tal.note')} value={note} onChange={setNote} maxLength={4000} />
      </div>
    </Dialog>
  );
}

/** Reads the role as it is stored (its names, reason and version), then opens the same form as for a new one. */
function EditRole({ id, onClose }: { id: string; onClose: () => void }) {
  const refusal = useRefusal();
  const toast = useToast();
  const role = useQuery({ queryKey: [...KEY, 'role', id], queryFn: () => criticalRoles.get(id), gcTime: 0, retry: false });
  useEffect(() => { if (role.isError && !role.data) { toast.error(refusal(role.error)); onClose(); } }, [role.isError]); // eslint-disable-line react-hooks/exhaustive-deps
  return role.data ? <RoleDialog role={role.data} onClose={onClose} /> : null;
}

/** A critical role, new or changed. A change is made to the role as it stands now: what was not touched here stays as somebody else may have left it meanwhile (R-3086, R-3087). */
function RoleDialog({ role, onClose }: { role?: CriticalRole; onClose: () => void }) {
  const { t } = useText();
  const { me } = useShell();
  const { locale } = useLocaleSettings();
  const toast = useToast();
  const client = useQueryClient();
  const reread = () => client.invalidateQueries({ queryKey: KEY });
  const answer = useChange(useAnswerWords(t('tal.error.generic')), reread);
  const lang = locale === 'ur' ? 'ur' : 'en';
  const at = (r?: CriticalRole) => ({ position: r?.positionId ?? '', code: r?.code ?? '', en: r?.nameI18n.en ?? '', ur: r?.nameI18n.ur ?? '', why: r?.rationale ?? '', followed: r?.isActive ?? true });
  const now = at(role);
  const [was] = useState(now);
  const [companyId, setCompany] = useState(role?.companyId ?? me.defaultCompanyId ?? me.companies[0]?.id ?? '');
  const [position, setPosition] = useState(was.position);
  const [code, setCode] = useState(was.code);
  const [en, setEn] = useState(was.en);
  const [ur, setUr] = useState(was.ur);
  const [why, setWhy] = useState(was.why);
  const [followed, setFollowed] = useState(was.followed);
  const positions = useQuery({ queryKey: ['hrm', 'talent', 'positions', companyId], enabled: companyId !== '', retry: false, queryFn: async () => (await positionsApi.list(companyId, null)).items });
  const save = () => {
    const nameUr = keepOr(was.ur, ur.trim(), now.ur);
    const body = {
      companyId, code: keepOr(was.code, code.trim(), now.code), nameI18n: { en: keepOr(was.en, en.trim(), now.en), ...(nameUr ? { ur: nameUr } : {}) }, positionId: keepOr(was.position, position, now.position),
      rationale: keepOr(was.why, why.trim(), now.why) || null, isActive: keepOr(was.followed, followed, now.followed),
    };
    void answer.run<unknown>(() => (role ? criticalRoles.update(role.id, { ...body, rowVersion: role.rowVersion }) : criticalRoles.create(body)), async () => { toast.success(t('tal.saved')); onClose(); await reread(); });
  };
  const place = (id: string) => { const p = (positions.data ?? []).find((x) => x.id === id); return p ? `${p.positionCode} ${p.title ?? ''}`.trim() : ''; };
  const follows = (on: boolean) => t(on ? 'tal.sc.followed.yes' : 'tal.sc.followed.no');
  return (
    <Dialog title={role ? t('tal.sc.changeOf', { role: role.code }) : t('tal.sc.role.add')} isOpen onOpenChange={(open) => { if (!open && !answer.busy) onClose(); }}
      actions={() => <>
        <Button variant="quiet" isDisabled={answer.busy} onPress={onClose}>{t('tal.cancel')}</Button>
        <Button variant="primary" isDisabled={!position || !code.trim() || !en.trim()} isPending={answer.busy} onPress={save}>{t('tal.save')}</Button>
      </>}>
      <div className="erp-tal-form">
        {answer.problem && <Banner tone="danger" title={answer.problem}>{null}</Banner>}
        {role && <Meanwhile values={[[t('tal.hc.line.position'), place(was.position), place(position), place(now.position)], [t('tal.sc.role.code'), was.code, code.trim(), now.code], [t('tal.sc.role.nameEn'), was.en, en.trim(), now.en],
          [t('tal.sc.role.nameUr'), was.ur, ur.trim(), now.ur], [t('tal.sc.role.why'), was.why, why.trim(), now.why], [t('tal.sc.followed'), follows(was.followed), follows(followed), follows(now.followed)]]} />}
        {!role && me.companies.length > 1 && <SelectField label={t('tal.company')} value={companyId} onChange={(v) => { setCompany(v); setPosition(''); }} options={me.companies.map((c) => ({ id: c.id, label: nameOf(c.name, lang, c.code) }))} />}
        <SelectField label={t('tal.hc.line.position')} isRequired value={position || null} onChange={setPosition} options={(positions.data ?? []).map((p) => ({ id: p.id, label: `${p.positionCode} ${p.title ?? ''}`.trim() }))} />
        <TextField label={t('tal.sc.role.code')} isRequired value={code} onChange={setCode} isCode />
        <TextField label={t('tal.sc.role.nameEn')} isRequired value={en} onChange={setEn} />
        <TextField label={t('tal.sc.role.nameUr')} value={ur} onChange={setUr} />
        <TextAreaField label={t('tal.sc.role.why')} value={why} onChange={setWhy} maxLength={4000} />
        {role && <SwitchField label={t('tal.sc.followed')} isSelected={followed} onChange={setFollowed} />}
        {role && !followed && <p className="erp-muted">{t('tal.sc.followed.help')}</p>}
      </div>
    </Dialog>
  );
}
