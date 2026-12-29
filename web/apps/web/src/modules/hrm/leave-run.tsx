// Leave work in the background (CR-230, R-3231; FR-HRM-LVE-11): HR starts it for a company with its own leave right, and the page follows it until it has ended.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner } from '@erp/ui';
import { formatDecimal, useLocaleSettings, useText } from '@erp/i18n';
import { leaveRunApi, type LeaveRunKind } from '../../api/leave-ledger';
import { useLeaveRefusal } from './leave-parts';

const POLL_MS = 3000;
const isOpen = (status: string) => status === 'queued' || status === 'running';

export function useLeaveRun(company: string) {
  const { server } = useText();
  const { numbers } = useLocaleSettings();
  const refusal = useLeaveRefusal();
  const queryClient = useQueryClient();
  const [run, setRun] = useState<{ kind: LeaveRunKind; id: string } | null>(null);
  const [starting, setStarting] = useState(false);
  const [refused, setRefused] = useState<string | null>(null);
  const state = useQuery({
    queryKey: ['hrm', 'leave-run', run?.id],
    queryFn: async () => {
      const now = await leaveRunApi.state(run?.kind as LeaveRunKind, run?.id as string);
      if (!isOpen(now.status)) await queryClient.invalidateQueries({ queryKey: ['hrm', 'leave'] });
      return now;
    },
    enabled: !!run,
    refetchInterval: (q) => (!q.state.data || isOpen(q.state.data.status) ? POLL_MS : false),
  });
  const status = state.data?.status;
  const start = async (kind: LeaveRunKind, leaveYear?: number) => {
    setStarting(true);
    setRefused(null);
    setRun(null);
    try {
      setRun({ kind, id: (await leaveRunApi.start(kind, company, leaveYear)).jobRunId });
    } catch (error) {
      setRefused(refusal(error));
    } finally {
      setStarting(false);
    }
  };
  const said = (key: string, values?: Record<string, string>) => server(`hrm.leave.run.${key}`, values) ?? '';
  return {
    start, starting, busy: starting || (!!run && !state.isError && (!status || isOpen(status))),
    view: (
      <div aria-live="polite">
        {refused && <Banner tone="danger">{refused}</Banner>}
        {run && !state.isError && (!status || isOpen(status)) && <p className="erp-muted">{said('running', { value: formatDecimal(String(Math.round(state.data?.progressPct ?? 0)), numbers) })}</p>}
        {status === 'succeeded' && <Banner tone="success">{said(run?.kind === 'year_end' ? 'done_preview' : 'done')}</Banner>}
        {(status === 'failed' || status === 'cancelled') && <Banner tone="danger" title={said('failed')}>{state.data?.error ? server(state.data.error) : null}</Banner>}
        {state.isError && <Banner tone="danger">{refusal(state.error)}</Banner>}
      </div>),
  };
}
