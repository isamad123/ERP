// "What my supervisor can see" (slice S1.67c Build item 19; FR-HRM-TFA-68): the page the server generates from the permission check for one of the person's own tasks: each thing a task
// records, and who sees it. It also says what is never shown. Not static text: the people and the permissions come from the server's answer.
import { useQuery } from '@tanstack/react-query';
import { ErrorPanel, Skeleton } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { tasksApi, type VisibilityParty } from '../../api/tasks';
import { personLabel, TASKS_KEY, useRefusal } from './tasks-parts';
import './tasks-messages';

function Party({ party }: { party: VisibilityParty }) {
  const { t } = useText();
  const who = party.person ? <bdi>{personLabel(party.person)}</bdi> : null;
  return <li>{t(`tf.vis.party.${party.kind}` as MessageKey)}{who && <> ({who})</>}</li>;
}

export function VisibilityPanel({ taskId }: { taskId: string }) {
  const { t, server } = useText();
  const refusal = useRefusal();
  const vis = useQuery({ queryKey: [...TASKS_KEY, 'visibility', taskId], queryFn: ({ signal }) => tasksApi.visibility(taskId, signal), retry: false });
  if (vis.isPending) return <Skeleton lines={4} />;
  if (vis.isError) return <ErrorPanel title={t('tf.loadError')} message={refusal(vis.error)} />;
  const v = vis.data;
  return (
    <div className="erp-stack">
      <p>{t('tf.vis.intro')}</p>
      <ul className="erp-stack" style={{ listStyle: 'none', padding: 0, margin: 0 }}>
        {v.items.map((item) => (
          <li key={item.code} className="erp-card erp-stack" aria-label={server(item.labelKey) ?? item.code}>
            <strong>{server(item.labelKey) ?? item.code}</strong>
            <ul>{item.parties.map((p, i) => <Party key={`${p.kind}-${i}`} party={p} />)}</ul>
          </li>))}
      </ul>
      {v.reviewerNotesHidden && <p className="erp-muted">{t('tf.vis.reviewerNotes')}</p>}
      {v.never.length > 0 && (<section className="erp-stack" aria-label={t('tf.vis.never')}><h3>{t('tf.vis.never')}</h3><ul>{v.never.map((n) => <li key={n}>{server(n) ?? n}</li>)}</ul></section>)}
    </div>
  );
}
