// The calendar file of an interview (FR-HRM-REC-06), from the interview of an application and from "My interviews" (S1.99, R-3049): fetched with the session and saved; a refusal is said in the server's words.
import { useState } from 'react';
import { Banner, Button } from '@erp/ui';
import { useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { interviewCalendar } from '../../api/recruitment-flow';
import './recruitment-flow-messages';

export function CalendarButton({ id }: { id: string }) {
  const { t, server } = useText();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const save = async () => {
    setBusy(true);
    setError(null);
    try { await interviewCalendar(id); } catch (e) { setError((e instanceof ApiProblem ? (e.status === 0 ? t('error.network') : server(e.key)) : null) ?? t('flow.err.other')); } finally { setBusy(false); }
  };
  return <><Button variant="quiet" isPending={busy} onPress={() => { void save(); }}>{t('flow.iv.calendar')}</Button>{error && <Banner tone="danger">{error}</Banner>}</>;
}
