// The handover and clearance tasks of a leaver (S1.70a and S1.70b, FR-HRM-ONB-15), shared since S1.71c by the field tasks and the exit function: a customer without field tasks still has them.
import { useState } from 'react';
import { View } from 'react-native';
import { CHECKLIST_OWNER_TYPE, taskReasonCode } from '@erp/mobile-api-client';
import type { ClearanceList, ClearanceTask } from '@erp/mobile-api-client';
import { formatDay, hasMessage } from '@erp/mobile-i18n';
import type { MessageKey } from '@erp/mobile-i18n';
import type { ProofController } from '../files/proof';
import { ProofSection } from '../files/ProofSection';
import { Body, Button, Card, Chip, useLook } from '../shell/ui';
import { Field, styles } from './ui';

export interface HandoverActions {
  markClearance(task: ClearanceTask, note: string): Promise<{ kind: 'done' } | { kind: 'offline' } | { kind: 'busy' } | { kind: 'refused'; code: string }>;
}

const reasonKey = (code: string): MessageKey => {
  const key = `tf.reason.${taskReasonCode(code)}`;
  return hasMessage(key) ? key : 'tf.reason.generic';
};

export function Handover({ controller, proof, list, onChanged }: { controller: HandoverActions; proof: ProofController | null; list: ClearanceList; onChanged: () => void }) {
  const { t } = useLook();
  return (
    <View style={styles.gap}>
      <Body muted>{t('tf.hand.intro')}</Body>
      {list.items.map((task) => <HandoverRow key={task.id} controller={controller} proof={proof} task={task} onChanged={onChanged} />)}
    </View>
  );
}

function HandoverRow({ controller, proof, task, onChanged }: { controller: HandoverActions; proof: ProofController | null; task: ClearanceTask; onChanged: () => void }) {
  const { t, language } = useLook();
  const [note, setNote] = useState('');
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const title = task.title[language] ?? task.title.en ?? '';
  return (
    <Card title={title}>
      <Body muted>{task.dueDate ? t('tf.due', { date: formatDay(language, task.dueDate) }) : t('tf.due.none')}</Body>
      <View style={styles.row}>
        {task.overdue ? <Chip label={t('tf.badge.overdue')} tone="bad" /> : null}
        {task.isClearance ? <Chip label={t('tf.hand.clearance')} tone="info" /> : null}
        {task.unclaimed ? <Chip label={t('tf.hand.unclaimed')} tone="info" /> : null}
      </View>
      <Field label={t('tf.hand.note')} value={note} onChange={setNote} maxLength={1000} multiline />
      {proof && !task.unclaimed ? <ProofSection proof={proof} ownerType={CHECKLIST_OWNER_TYPE} ownerId={task.id} canAdd={task.status === 'pending'} sensitive /> : null}
      {message ? <Body>{message}</Body> : null}
      <Button label={t('tf.hand.done')} busy={busy} onPress={() => {
        setBusy(true);
        void controller.markClearance(task, note).then((r) => {
          setBusy(false);
          if (r.kind === 'done') onChanged();
          else if (r.kind !== 'busy') setMessage(r.kind === 'offline' ? t('tf.needs_connection') : t(reasonKey(r.code)));
        });
      }} />
    </Card>
  );
}
