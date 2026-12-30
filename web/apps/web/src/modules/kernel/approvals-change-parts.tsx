// What a change waiting for a second person says about itself (slice S1.12d Build item 22): its heading in plain words and its details, for the list, the decision and the approval of several together (G28).
import type { ReactNode } from 'react';
import { formatDate, isolate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { nameOf, type ChangeDetail, type ChangeRequest } from '../../api/workflow';
import './approvals-together-messages';

const LABELS = ['changes.detail.role', 'changes.detail.company', 'changes.detail.from', 'changes.detail.to', 'changes.detail.endDate', 'changes.detail.member',
  'changes.detail.permissionsAdded', 'changes.detail.permissionsRemoved', 'changes.detail.dataScopes', 'changes.detail.fieldRules', 'changes.detail.settingKey',
  'changes.detail.layer', 'changes.detail.newValue', 'changes.detail.version', 'changes.detail.previousEmail', 'changes.detail.newEmail',
  'changes.detail.operation', 'changes.detail.bankAccount', 'changes.detail.bankCode', 'changes.detail.accountTitle', 'changes.detail.accountNumber', 'changes.detail.iban', 'changes.detail.currency',
  'changes.detail.mergeInto', 'changes.detail.sodSides', 'changes.detail.sodSeverity',
  'changes.detail.sodRolesBoth', 'changes.detail.sodPeopleBoth', 'changes.detail.tickedFor'] as const;

const KEYS = ['changes.detail.allCompanies', 'changes.detail.reset', 'changes.layer.tenant', 'changes.layer.company', 'changes.layer.role', 'changes.layer.user', 'changes.layer.pack',
  'changes.operation.create', 'changes.operation.update', 'changes.operation.delete', 'changes.detail.removed', 'changes.detail.changed',
  'changes.sod.add', 'changes.sod.change', 'changes.sod.end', 'changes.sod.severity.block', 'changes.sod.severity.warn', 'changes.detail.tickedByHand', 'changes.detail.tickedForEverybody'] as const;

/** A kind with a text of its own has a plain-words title, others a general one. */
export function useChangeHeading(): (change: ChangeRequest) => string {
  const { t, has } = useText();
  const { locale } = useLocaleSettings();
  return (change) => {
    const title = `approvals.changes.kind.${change.kind}`;
    const subject = nameOf(change.subject, locale);
    return t(has(title) ? (title as MessageKey) : 'approvals.changes.kind.other', { subject: subject ? isolate(subject) : t('approvals.changes.unnamed') });
  };
}

export function ChangeFacts({ change }: { change: ChangeRequest }) {
  return <dl className="erp-facts">{change.details.map((d, i) => <DetailRow key={`${d.label}-${i}`} detail={d} />)}</dl>;
}

function DetailRow({ detail }: { detail: ChangeDetail }) {
  const { t, server } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  // A module's own labels and values are server text keys (S1.20d: HR payment accounts); they load with the module texts.
  const label = (LABELS as readonly string[]).includes(detail.label) ? t(`approvals.${detail.label}` as MessageKey) : server(detail.label) ?? detail.label;
  let value: ReactNode;
  switch (detail.type) {
    case 'date':
      value = detail.date ? formatDate(detail.date, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) : '';
      break;
    case 'names':
      value = isolate(nameOf(detail.names, locale)) || t('approvals.field.empty');
      break;
    case 'key':
      value = detail.text && (KEYS as readonly string[]).includes(detail.text) ? t(`approvals.${detail.text}` as MessageKey) : (detail.text ? server(detail.text) ?? detail.text : '');
      break;
    case 'items':
      value = (
        <ul className="erp-change-items">
          {(detail.items ?? []).map((item) => <li key={item}>{server(`permissions.${item}`) ?? <span className="erp-code">{item}</span>}</li>)}
        </ul>
      );
      break;
    default:
      value = <span className="erp-code">{detail.text ?? ''}</span>;
  }
  return (
    <>
      <dt>{label}</dt>
      <dd>{value}</dd>
    </>
  );
}
