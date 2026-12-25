// The automated actions of an approval route (slice S1.74c, FR-KRN-WFL-11, R-1702): a notice to the holders of a role, or an event for the
// customer's webhooks, when the route passes a point. They decide nothing. A module's own action, a named person or a condition written elsewhere
// is kept as it is; the server checks everything again.
import { Plus, Trash2 } from 'lucide-react';
import { Button, IconButton, SelectField, type Option } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import type { ActionJson, StepJson } from '../../api/routes';
import { nameOf, type Names } from '../../api/workflow';

const MAX_ACTIONS = 20;
const TRIGGERS = ['submitted', 'step_approved', 'approved', 'rejected'] as const;

export function ActionList({ actions, steps, roles, readOnly, onChange }: { actions: ActionJson[]; steps: StepJson[]; roles: { code: string; nameI18n: Names }[]; readOnly: boolean; onChange: (actions: ActionJson[]) => void }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const patch = (index: number, action: ActionJson) => onChange(actions.map((a, i) => (i === index ? action : a)));
  const nextKey = () => {
    let n = actions.length + 1;
    while (actions.some((a) => a.key === `action_${n}`)) n += 1;
    return `action_${n}`;
  };
  const stepOptions: Option[] = steps.map((s) => ({ id: s.key, label: s.key }));
  const roleOptions: Option[] = roles.map((r) => ({ id: r.code, label: nameOf(r.nameI18n, locale) || r.code, detail: r.code }));
  return (
    <section className="erp-stack" aria-label={t('routes.actions.title')}>
      <h3 className="erp-h3">{t('routes.actions.title')}</h3>
      <p className="erp-small erp-muted">{t('routes.actions.help')}</p>
      {actions.map((a, i) => (
        <div key={a.key} className="erp-card erp-config-card">
          <div className="erp-row erp-wrap">
            <SelectField label={t('routes.actions.when')} options={TRIGGERS.map((w) => ({ id: w, label: t(`routes.actions.when.${w}` as MessageKey) }))} value={a.when} isDisabled={readOnly}
              onChange={(when) => patch(i, { ...a, when: when as ActionJson['when'], step: when === 'step_approved' ? (a.step ?? steps[0]?.key) : undefined })} />
            {a.when === 'step_approved' && <SelectField label={t('routes.actions.step')} options={stepOptions} value={a.step ?? ''} isDisabled={readOnly} onChange={(step) => patch(i, { ...a, step })} />}
            <SelectField label={t('routes.actions.kind')} value={a.kind} isDisabled={readOnly || a.kind === 'handler'}
              options={(a.kind === 'handler' ? (['handler'] as const) : (['notify', 'webhook'] as const)).map((k) => ({ id: k, label: t(`routes.actions.kind.${k}` as MessageKey) }))}
              onChange={(kind) => patch(i, { key: a.key, when: a.when, step: a.step, condition: a.condition, kind: kind as ActionJson['kind'], ...(kind === 'notify' ? { role: roles[0]?.code ?? '' } : {}) })} />
            {a.kind === 'notify' && !a.user_id && <SelectField label={t('routes.approver.role.label')} isRequired options={roleOptions} placeholder={t('routes.approver.role.pick')} value={a.role ?? ''} isDisabled={readOnly} onChange={(role) => patch(i, { ...a, role })} />}
            {!readOnly && <IconButton label={t('routes.actions.remove', { n: i + 1 })} icon={<Trash2 size={16} aria-hidden="true" />} onPress={() => onChange(actions.filter((_, x) => x !== i))} />}
          </div>
          {a.condition && <p className="erp-small erp-muted">{t('routes.actions.conditional')}</p>}
        </div>
      ))}
      {!readOnly && actions.length < MAX_ACTIONS && (
        <div><Button variant="secondary" icon={<Plus size={16} aria-hidden="true" />} onPress={() => onChange([...actions, { key: nextKey(), when: 'approved', kind: 'webhook' }])}>{t('routes.actions.add')}</Button></div>
      )}
    </section>
  );
}
