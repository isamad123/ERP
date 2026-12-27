// Ownership of companies (slice S1.97 item 3; FR-KRN-ORG-07, R-1706): which company owns which, how much, and from when to when. One owner per company and day and never a circle are the server's rules.
// Nothing adds companies up from it in Release 1; it is a record for whoever does.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Button, EmptyState, PageHeader, SelectField, StatusChip, TextField } from '@erp/ui';
import { formatDecimal, isolate, useLocaleSettings, useText, type NumberPreferences } from '@erp/i18n';
import { companyApi, type Ownership } from '../../api/company';
import { companyName, useShell } from '../../shell/context';
import { useFormats } from '../admin/ops-parts';
import { keepOr, Meanwhile } from '../../app/answer';
import { Day, isDay, Loaded, SaveDialog, Table } from './company-parts';

const KEY = ['org', 'ownership'];
const PERCENT = /^\d{1,3}(\.\d{1,4})?$/;
const share = (value: string, numbers: NumberPreferences) => isolate(`${formatDecimal(value.includes('.') ? value.replace(/\.?0+$/, '') : value, numbers)}%`);

function useCompanyName() {
  const { me } = useShell();
  const { locale } = useLocaleSettings();
  const { t } = useText();
  return (id: string) => { const c = me.companies.find((x) => x.id === id); return c ? companyName(c, locale) : t('co.own.other'); };
}

export default function OwnershipScreen() {
  const { t } = useText();
  const { me, can, writable } = useShell();
  const { numbers, timeZone } = useLocaleSettings();
  const f = useFormats();
  const nameOf = useCompanyName();
  useDocumentTitle(t('co.own.title'));
  const [open, setOpen] = useState<string | null>(null);
  const today = new Intl.DateTimeFormat('en-CA', { timeZone, year: 'numeric', month: '2-digit', day: '2-digit' }).format(new Date());
  const list = useQuery({ queryKey: KEY, queryFn: ({ signal }) => companyApi.ownership(signal), refetchOnMount: 'always' });
  // The server asks the right for both companies of a link.
  const manage = (id: string) => writable && can('org.company_relationships.manage', id);
  const mine = me.companies.filter((c) => manage(c.id));
  // The server names a link only to whoever may see the owner: for somebody without the right for all companies an empty list is not "none" (R-3092).
  const seesAll = me.permissions.some((p) => p.code === 'org.company_relationships.read' && p.companies === null);
  const link = list.data?.find((o) => o.id === open);
  const stateOf = (o: Ownership) => (o.validFrom > today ? 'coming' : o.validTo !== null && o.validTo <= today ? 'ended' : 'now');
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('co.own.title')} description={t('co.own.description')} actions={mine.length > 1 ? <Button variant="primary" onPress={() => setOpen('new')}>{t('co.own.new')}</Button> : undefined} />
      <Loaded query={list}>{(rows) => (rows.length === 0 ? <EmptyState title={t(seesAll ? 'co.own.none' : 'co.own.noneSeen')}>{mine.length > 1 ? t('co.own.none.body') : seesAll && me.companies.length === 1 ? t('co.own.one') : null}</EmptyState> : (
        <Table label={t('co.own.title')} heads={[t('co.own.owner'), t('co.own.owned'), t('co.own.percent'), t('co.from'), t('co.own.until'), t('co.state'), t('co.actions')]}>
          {[...rows].sort((a, b) => nameOf(a.parentCompanyId).localeCompare(nameOf(b.parentCompanyId)) || a.validFrom.localeCompare(b.validFrom)).map((o) => {
            const state = stateOf(o);
            return (
              <tr key={o.id}>
                <th scope="row"><bdi>{nameOf(o.parentCompanyId)}</bdi></th><td><bdi>{nameOf(o.subsidiaryCompanyId)}</bdi></td>
                <td>{share(o.ownershipPercent, numbers)}</td><td>{f.day(o.validFrom)}</td><td>{o.validTo ? f.day(o.validTo) : ''}</td>
                <td><StatusChip status={state === 'now' ? 'active' : state === 'coming' ? 'draft' : 'inactive'} label={t(`co.own.state.${state}`)} /></td>
                <td>{manage(o.parentCompanyId) && manage(o.subsidiaryCompanyId) && <Button variant="secondary" aria-label={t('co.own.change.aria', { owner: nameOf(o.parentCompanyId), owned: nameOf(o.subsidiaryCompanyId) })} onPress={() => setOpen(o.id)}>{t('co.change')}</Button>}</td>
              </tr>
            );
          })}
        </Table>
      ))}</Loaded>
      {(open === 'new' || link) && <LinkDialog link={link ?? null} companies={mine.map((c) => ({ id: c.id, label: nameOf(c.id), detail: c.code }))} onClose={() => setOpen(null)} />}
    </div>
  );
}

/** A new link, or the correction of one: the percentage and the end (the companies and the first day stay). An end that is set can be moved, not taken away. */
function LinkDialog({ link, companies, onClose }: { link: Ownership | null; companies: { id: string; label: string; detail: string }[]; onClose: () => void }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const f = useFormats();
  const nameOf = useCompanyName();
  const [was] = useState({ percent: link?.ownershipPercent ?? '', until: link?.validTo ?? '' });
  const [owner, setOwner] = useState<string | null>(null);
  const [owned, setOwned] = useState<string | null>(null);
  const [percent, setPercent] = useState(was.percent);
  const [from, setFrom] = useState(link?.validFrom ?? '');
  const [until, setUntil] = useState(was.until);
  const [tried, setTried] = useState(false);
  const good = PERCENT.test(percent.trim());
  const emptied = was.until !== '' && until === '';
  // In the reader's own form (R-3098).
  const shareOf = (value: string) => (PERCENT.test(value.trim()) ? share(value.trim(), numbers) : value);
  const dayOf = (iso: string | null) => (iso && isDay(iso) ? f.day(iso) : '');
  return (
    <SaveDialog title={link ? t('co.own.change.aria', { owner: nameOf(link.parentCompanyId), owned: nameOf(link.subsidiaryCompanyId) }) : t('co.own.new')} action={t('co.save')} done={t('co.saved')} reload={[KEY]} onClose={onClose}
      ready={() => { setTried(true); return good && isDay(from) && (until === '' ? !emptied : isDay(until)) && (link !== null || (owner !== null && owned !== null)); }}
      send={() => (link ? companyApi.changeOwnership(link.id, { ownershipPercent: keepOr(was.percent, percent.trim(), link.ownershipPercent), validTo: keepOr(was.until, until, link.validTo ?? '') || null, rowVersion: link.rowVersion })
        : companyApi.addOwnership({ parentCompanyId: owner ?? '', subsidiaryCompanyId: owned ?? '', ownershipPercent: percent.trim(), validFrom: from, validTo: until || null }))}>
      {link && <Meanwhile values={[[t('co.own.percent'), shareOf(was.percent), shareOf(percent), shareOf(link.ownershipPercent)], [t('co.own.until'), dayOf(was.until), dayOf(until), dayOf(link.validTo)]]} />}
      {!link && <>
        <SelectField label={t('co.own.owner')} isRequired options={companies} value={owner} onChange={setOwner} error={tried && owner === null ? t('co.need') : null} />
        <SelectField label={t('co.own.owned')} isRequired options={companies} value={owned} onChange={setOwned} error={tried && owned === null ? t('co.need') : null} />
      </>}
      <TextField label={t('co.own.percent')} help={t('co.own.percent.help')} isRequired autoComplete="off" maxLength={8} value={percent} onChange={setPercent} error={tried && !good ? t('co.own.percent.help') : null} />
      {!link && <Day label={t('co.from')} value={from} onChange={setFrom} error={tried && !isDay(from) ? t('co.need') : null} />}
      <Day label={t('co.own.until')} help={t('co.own.until.help')} isRequired={false} value={until} onChange={setUntil} error={emptied ? t('co.own.until.kept') : null} />
    </SaveDialog>
  );
}
