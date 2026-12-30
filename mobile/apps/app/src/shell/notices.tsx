// The page of notices on the phone (part G12, B80; FR-HRM-NTF-09, FR-HRM-NTF-07): newest first, open one to read its text and go to its screen, mark all read, older ones.
// Online only: the server holds the list and nothing of it is kept here.
import { useCallback, useEffect, useState } from 'react';
import { View } from 'react-native';
import { fetchNotices, markAllNoticesRead, markNoticeRead } from '@erp/mobile-api-client';
import type { ApiClient, Notice } from '@erp/mobile-api-client';
import { formatDay } from '@erp/mobile-i18n';
import { parseDeepLink } from './navigation';
import { Body, Button, Card, useLook } from './ui';
import { styles } from '../work/ui';

export function NoticesScreen({ api, open, id }: { api: () => ApiClient | null; open: (link: string) => void; id: string | null }) {
  const { t, language } = useLook();
  const [rows, setRows] = useState<Notice[] | null>(null);
  const [total, setTotal] = useState(0);
  const [picked, setPicked] = useState<string | null>(id);
  const [failed, setFailed] = useState(false);
  const load = useCallback(async (offset: number) => {
    const client = api();
    if (!client) return;
    try {
      const page = await fetchNotices(client, offset);
      setFailed(false);
      setTotal(page.total);
      setRows((before) => (offset === 0 ? page.items : [...(before ?? []), ...page.items.filter((n) => !before?.some((b) => b.id === n.id))]));
    } catch {
      setFailed(true);
    }
  }, [api]);
  useEffect(() => {
    void load(0);
  }, [load]);
  useEffect(() => setPicked(id), [id]);
  const read = useCallback((notice: Notice) => {
    const client = api();
    if (!client || notice.read) return;
    // A mark that does not arrive changes nothing here: the notice stays unread.
    void markNoticeRead(client, notice.id).then(() => setRows((before) => before?.map((n) => (n.id === notice.id ? { ...n, read: true } : n)) ?? before), () => undefined);
  }, [api]);
  const shown = rows?.find((n) => n.id === picked);
  useEffect(() => {
    if (shown) read(shown);
  }, [shown, read]);
  const readAll = async () => {
    const client = api();
    if (!client) return;
    try {
      await markAllNoticesRead(client);
    } catch {
      setFailed(true);
    }
    await load(0);
  };
  const day = (at: string) => (at ? formatDay(language, at.slice(0, 10)) : '');
  return (
    <View style={styles.gap}>
      {failed ? <Body>{t('widget.offline')}</Body> : null}
      {failed ? <Button label={t('sync.upload.retry')} secondary onPress={() => void load(0)} /> : null}
      {rows !== null && rows.length === 0 ? <Body muted>{t('widget.notifications.empty')}</Body> : null}
      {rows?.some((n) => !n.read) ? <Button label={t('notices.all')} secondary onPress={() => void readAll()} /> : null}
      {rows?.map((n) => (
        <Card key={n.id} title={n.read ? n.title : `● ${n.title}`} label={n.read ? n.title : `${n.title}, ${t('widget.notifications.unread', { count: 1 })}`}>
          <Body muted>{day(n.createdAt)}</Body>
          {picked === n.id ? (
            <>
              <Body>{n.body}</Body>
              {parseDeepLink(n.link) && parseDeepLink(n.link)?.destination !== 'home' ? <Button label={t('notices.open')} onPress={() => open(n.link as string)} /> : null}
            </>
          ) : <Button label={t('notices.read')} secondary onPress={() => setPicked(n.id)} />}
        </Card>
      ))}
      {rows !== null && rows.length < total ? <Button label={t('notices.older')} secondary onPress={() => void load(rows.length)} /> : null}
    </View>
  );
}
