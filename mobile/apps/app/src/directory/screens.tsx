// The staff directory screen (slice S1.71a; FR-HRM-MOB-141, MUX-05, MUX-08): a search of at least two letters, the people found, and for each the details the company shows. No export; no
// organisation chart (S1.71 open point 2).
import { useState } from 'react';
import { Linking, View } from 'react-native';
import type { Colleague } from '@erp/mobile-api-client';
import { SEARCH_MIN } from '@erp/mobile-api-client';
import { Body, Button, Card, useLook } from '../shell/ui';
import { useLoaded } from '../work/useLoaded';
import { Field, styles } from '../work/ui';
import type { DirectoryController } from './controller';

export function DirectoryScreen({ controller }: { controller: DirectoryController }) {
  const { t } = useLook();
  const [term, setTerm] = useState('');
  const [asked, setAsked] = useState('');
  const { value } = useLoaded(() => controller.find(asked), [controller, asked]);
  if (value?.kind === 'denied') return <Body>{t('dr.denied')}</Body>;
  return (
    <View style={styles.gap}>
      <Field label={t('dr.search')} value={term} onChange={setTerm} onSubmit={() => setAsked(term)} />
      <Button label={t('dr.find')} secondary onPress={() => setAsked(term)} />
      {term.trim().length === 1 ? <Body muted>{t('dr.min', { count: SEARCH_MIN })}</Body> : null}
      {value === null ? <Body muted>{t('dr.loading')}</Body>
        : value.kind === 'offline' ? <Body muted>{t('dr.needs_connection')}</Body>
        : value.kind === 'error' ? <Body>{t('dr.failed')}</Body>
        : !value.value.enabled ? <Body>{t('dr.off')}</Body> : (
          <>
            {value.kind === 'kept' ? <Body muted>{t('dr.kept')}</Body> : null}
            {value.value.people.length === 0 ? <Body muted>{t('dr.none')}</Body> : value.value.people.map((p) => <Person key={p.id} person={p} />)}
            {value.value.more ? <Body muted>{t('dr.more')}</Body> : null}
          </>
        )}
    </View>
  );
}

/** The phone's own dialler or mail program; a phone without one does nothing. */
const open = (url: string) => void Linking.openURL(url).catch(() => undefined);

function Person({ person }: { person: Colleague }) {
  const { t, language } = useLook();
  const { workPhone, workEmail } = person;
  const name = (language === 'ur' ? person.nameLocal : null) ?? person.name ?? person.employeeNo ?? t('dr.hidden_name');
  return (
    <Card title={name}>
      {person.title ? <Body>{person.title}</Body> : null}
      {person.unit ? <Body muted>{person.unit}</Body> : null}
      {person.location ? <Body muted>{person.location}</Body> : null}
      {workPhone ? <Button label={t('dr.call', { number: workPhone })} secondary onPress={() => open(`tel:${workPhone.replace(/[^+0-9]/g, '')}`)} /> : null}
      {workEmail ? <Button label={t('dr.mail', { address: workEmail })} secondary onPress={() => open(`mailto:${encodeURIComponent(workEmail)}`)} /> : null}
      {person.employeeNo && name !== person.employeeNo ? <Body muted>{t('dr.number', { number: person.employeeNo })}</Body> : null}
    </Card>
  );
}
