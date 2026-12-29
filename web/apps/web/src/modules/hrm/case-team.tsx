// The team of a case (slice S1.72e; FR-HRM-ERL-01, BR-14): who is on it, in which role, whether they declared no conflict, and who left and why. Only an owner adds or removes
// members; a new member reads nothing until they declare. The server refuses a party, somebody who declared a conflict before, and a party's line manager on a sensitive case.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Button, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, type Option } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { CASE_ROLES, casesApi, type CaseMember } from '../../api/cases';
import { PersonPicker } from '../admin/users-parts';
import { useCase } from './case-context';
import { ActionDialog, CASES_KEY, CONFIDENTIAL, MAX_REASON, useTeamSearch, useCaseFormat, useCaseRefusal } from './cases-parts';

const CONFLICT = 'declared_conflict: ';

export function TeamTab() {
  const { t } = useText();
  const f = useCaseFormat();
  const { c, members, owner, writable, nameOf } = useCase();
  const [adding, setAdding] = useState(false);
  const [removing, setRemoving] = useState<CaseMember | null>(null);
  const [history, setHistory] = useState(false);
  const open = c.status !== 'closed' && c.status !== 'withdrawn';
  const now = members.filter((m) => m.removedAt === null);
  const left = members.filter((m) => m.removedAt !== null);
  const why = (m: CaseMember) => (m.removedReason?.startsWith(CONFLICT) ? t('cas.team.conflict', { reason: m.removedReason.slice(CONFLICT.length) }) : m.removedReason ?? '');
  return (
    <section className="erp-stack" aria-label={t('cas.page.team')}>
      {owner && open && <div><Button variant="primary" isDisabled={!writable} onPress={() => setAdding(true)}>{t('cas.team.add')}</Button></div>}
      <ScrollRegion label={t('cas.page.team')}>
        <table className="erp-table erp-case-table">
          <caption className="erp-visually-hidden">{t('cas.page.team')}</caption>
          <thead><tr><th scope="col">{t('cas.team.person')}</th><th scope="col">{t('cas.team.role')}</th><th scope="col">{t('cas.team.state')}</th><th scope="col">{t('cas.team.since')}</th>{owner && open && <th scope="col">{t('cas.team.actions')}</th>}</tr></thead>
          <tbody>{now.map((m) => (
            <tr key={m.id}>
              <th scope="row"><bdi>{nameOf(m.userId)}</bdi></th><td>{t(`cas.role.${m.role}` as MessageKey)}</td>
              <td>{m.declaredAt ? <StatusChip status="approved" label={t('cas.team.clear')} /> : <StatusChip status="pending" label={t('cas.team.waiting')} />}</td>
              <td>{f.entered(m.addedAt)}</td>
              {owner && open && <td><Button variant="quiet" isDisabled={!writable} onPress={() => setRemoving(m)}>{t('cas.team.remove')} <span className="erp-visually-hidden"><bdi>{nameOf(m.userId)}</bdi> {t(`cas.role.${m.role}` as MessageKey)}</span></Button></td>}
            </tr>))}</tbody>
        </table>
      </ScrollRegion>
      {left.length > 0 && (<>
        <h3>{t('cas.team.left')}</h3>
        <ul className="erp-case-list">
          {left.map((m) => <li key={m.id}><bdi>{nameOf(m.userId)}</bdi> · {t(`cas.role.${m.role}` as MessageKey)} · {f.day(m.removedAt)}{why(m) && <> · <bdi>{why(m)}</bdi></>}</li>)}
        </ul>
      </>)}
      <div><Button variant="quiet" aria-expanded={history} onPress={() => setHistory(!history)}>{t(history ? 'cas.history.hide' : 'cas.history.show')}</Button></div>
      {history && <StageHistory />}
      {adding && <AddMember onClose={() => setAdding(false)} />}
      {removing && <RemoveMember member={removing} onClose={() => setRemoving(null)} />}
    </section>
  );
}

function AddMember({ onClose }: { onClose: () => void }) {
  const { t } = useText();
  const { c } = useCase();
  const [person, setPerson] = useState<Option | null>(null);
  const [role, setRole] = useState('');
  const findTeam = useTeamSearch(c.companyId);
  return (
    <ActionDialog title={t('cas.team.add')} submit={t('cas.team.add.send')} isDisabled={!person || role === ''} done={t('cas.team.added')} onClose={onClose}
      send={() => casesApi.addMember(c.id, { userId: person?.id ?? '', role })}>
      <p>{t('cas.team.add.body')}</p>
      <PersonPicker label={t('cas.team.person')} isRequired value={person} onChange={setPerson} find={findTeam} />
      <SelectField label={t('cas.team.role')} isRequired options={CASE_ROLES.map((r) => ({ id: r, label: t(`cas.role.${r}` as MessageKey) }))} value={role} onChange={setRole} />
      {role !== '' && <p className="erp-help">{t(`cas.role.${role}.help` as MessageKey)}</p>}
    </ActionDialog>
  );
}

function RemoveMember({ member, onClose }: { member: CaseMember; onClose: () => void }) {
  const { t } = useText();
  const { c, nameOf } = useCase();
  const [reason, setReason] = useState('');
  return (
    <ActionDialog title={t('cas.team.remove')} submit={t('cas.team.remove')} danger isDisabled={reason.trim() === ''} done={t('cas.team.removed')} onClose={onClose} send={() => casesApi.removeMember(c.id, member.id, reason.trim())}>
      <p>{t('cas.team.remove.body', { name: nameOf(member.userId), role: t(`cas.role.${member.role}` as MessageKey) })}</p>
      <TextAreaField label={t('cas.reason')} isRequired value={reason} onChange={setReason} maxLength={MAX_REASON} />
    </ActionDialog>
  );
}

function StageHistory() {
  const { t } = useText();
  const f = useCaseFormat();
  const refusal = useCaseRefusal();
  const { c, purpose, nameOf } = useCase();
  const log = useQuery({ queryKey: [...CASES_KEY, 'case', c.id, purpose, 'stages'], queryFn: ({ signal }) => casesApi.stageLog(c.id, purpose, signal), ...CONFIDENTIAL });
  const stage = (code: string | null) => (code ? f.name(c.stages.find((s) => s.code === code)?.name, code) : '');
  if (log.isPending) return <Skeleton lines={3} />;
  if (log.isError) return <ErrorPanel title={t('cas.loadError')} message={refusal(log.error)} />;
  if (log.data.length === 0) return <EmptyState title={t('cas.history.empty')} />;
  return (
    <ScrollRegion label={t('cas.history')}>
      <table className="erp-table erp-case-table">
        <caption className="erp-visually-hidden">{t('cas.history')}</caption>
        <thead><tr><th scope="col">{t('cas.history.when')}</th><th scope="col">{t('cas.col.stage')}</th><th scope="col">{t('cas.history.by')}</th><th scope="col">{t('cas.reason')}</th><th scope="col">{t('cas.col.due')}</th></tr></thead>
        <tbody>{log.data.map((s) => (
          <tr key={s.id}><td>{c.source === 'anonymous' && s.from === null ? f.entered(s.at) : f.when(s.at)}</td><td>{s.from ? t('cas.history.move', { from: stage(s.from), to: stage(s.to) }) : stage(s.to)}</td>
            <td><bdi>{s.from === null && c.source === 'anonymous' ? t('cas.source.anonymous') : nameOf(s.byUserId)}</bdi></td><td><bdi>{s.reason === 'appeal' ? t('cas.appealed') : s.reason}</bdi></td><td>{f.lastDay(s.deadlineAt)}</td></tr>))}</tbody>
      </table>
    </ScrollRegion>
  );
}
