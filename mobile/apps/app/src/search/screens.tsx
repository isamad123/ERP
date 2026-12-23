// The global search screen (slice S1.71a; FR-HRM-MUX-11, MUX-05, MUX-08): the hits grouped by source, each opening the screen that holds it.
import { useEffect, useState } from 'react';
import { View } from 'react-native';
import type { SearchGroup } from '@erp/mobile-api-client';
import { Body, Button, Card, useLook } from '../shell/ui';
import { Field, styles } from '../work/ui';
import { word } from '../work/says';
import type { Loaded } from '../work/base';
import type { SearchController } from './controller';

export function SearchScreen({ controller }: { controller: SearchController }) {
  const { t } = useLook();
  const [term, setTerm] = useState('');
  const [result, setResult] = useState<Loaded<SearchGroup[]> | 'busy' | null>(null);
  const [recent, setRecent] = useState<string[]>([]);
  useEffect(() => { void controller.history().then(setRecent); }, [controller]);
  const run = async (q: string) => {
    setTerm(q);
    setResult('busy');
    setResult(await controller.search(q));
    setRecent(await controller.history());
  };
  return (
    <View style={styles.gap}>
      <Field label={t('fnd.search')} value={term} onChange={setTerm} onSubmit={() => void run(term)} />
      <Button label={t('fnd.go')} onPress={() => void run(term)} />
      {result === null && recent.length > 0 ? (
        <Card title={t('fnd.recent')}>
          {recent.map((r) => <Button key={r} label={r} secondary onPress={() => void run(r)} />)}
          <Button label={t('fnd.forget')} secondary onPress={() => void controller.forget().then(() => setRecent([]))} />
        </Card>
      ) : null}
      {result === 'busy' ? <Body muted>{t('fnd.loading')}</Body> : result && result.kind !== 'server' ? <Body muted>{t(result.kind === 'offline' ? 'fnd.needs_connection' : 'fnd.failed')}</Body> : result && result.value.length === 0 ? <Body muted>{t('fnd.none')}</Body> : result ? result.value.map((g) => (
        <Card key={g.kind} title={word(t, 'fnd.group', g.kind)}>
          {g.items.map((i) => (
            <View key={i.id} style={styles.item}>
              <Button label={i.title} secondary onPress={() => controller.open(g.kind, i.id)} />
              {i.detail ? <Body muted>{i.detail}</Body> : null}
            </View>
          ))}
        </Card>
      )) : null}
    </View>
  );
}
