// The benefits and tax-declaration screens of the app (slice S1.71b Build items 10 and 11; FR-HRM-CMP-05, MSEC-09, MSEC-10, MUX-05, MUX-08). The person's own benefits (plans, who is covered,
// claims and their status) and tax declarations (lines with declared and verified amounts, status, submit), behind a fresh proof. The screen holds the secure window (no screenshot).
// Amounts come from the server as exact decimals and are shown through `formatMoney`; an amount the server leaves out is "hidden", never zero. Benefits are read only; a declaration is
// viewed and submitted here and its documents are added on the web.
import { useEffect, useState } from 'react';
import type { ReactNode } from 'react';
import { StyleSheet, View } from 'react-native';
import { claimChip, declarationChip } from '@erp/mobile-api-client';
import type { BenefitClaim, BenefitEnrolment, MyBenefits, MyDeclarations, TaxDeclaration } from '@erp/mobile-api-client';
import { formatDay, formatMoney, hasMessage } from '@erp/mobile-i18n';
import type { Language, MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import { Body, Button, Card, Chip, colours, useLook, TextInput } from '../shell/ui';
import type { Translate } from '../shell/ui';
import { holdSecureWindow } from '../files/secure';
import type { BenefitsController, Gated } from './controller';
import { useLoaded } from '../work/useLoaded';

const pick = (name: Record<string, string>, language: Language, fallback = '') => name[language] ?? name.en ?? Object.values(name)[0] ?? fallback;
const textOf = (t: Translate, key: string, fallback: MessageKey) => (hasMessage(key) ? t(key) : t(fallback));
const dayOf = (language: Language, iso: string | null) => (iso ? formatDay(language, iso.slice(0, 10)) : '');

function reasonText(t: Translate, code: string): string {
  const last = code.split('.').pop() ?? '';
  return textOf(t, `bn.reason.${['not_trusted', 'not_found', 'forbidden', 'empty', 'sent', 'locked', 'changed'].includes(last) ? last : 'generic'}`, 'bn.reason.generic');
}

/** An amount through the money formatter, or the word "hidden" when the server left it out (never zero). */
function Amount({ value, currency }: { value: string | null; currency: string | null }) {
  const { t, language } = useLook();
  return <Body>{value === null ? t('bn.hidden') : formatMoney(language, value, currency)}</Body>;
}

export function BenefitsScreen({ controller, initial = 'benefits' }: { controller: BenefitsController; initial?: 'benefits' | 'tax' }) {
  const { t } = useLook();
  const [tab, setTab] = useState<'benefits' | 'tax'>(initial);
  const [proven, setProven] = useState(0);
  useEffect(() => holdSecureWindow(), []);
  return (
    <View style={styles.gap}>
      <View accessibilityRole="tablist" style={styles.row}>
        <Button label={t('bn.tab.benefits')} secondary={tab !== 'benefits'} role="tab" selected={tab === 'benefits'} onPress={() => setTab('benefits')} />
        <Button label={t('bn.tab.tax')} secondary={tab !== 'tax'} role="tab" selected={tab === 'tax'} onPress={() => setTab('tax')} />
      </View>
      {tab === 'benefits' ? <Benefits controller={controller} proven={proven} onProved={() => setProven(proven + 1)} /> : <Tax controller={controller} proven={proven} onProved={() => setProven(proven + 1)} />}
    </View>
  );
}

function Gate<T>({ value, reload, onProved, controller, children }: { value: Gated<T> | null; reload: () => void; onProved: () => void; controller: BenefitsController; children: (v: T) => ReactNode }) {
  const { t } = useLook();
  if (value === null) return <Body muted>{t('bn.loading')}</Body>;
  if (value.kind === 'needs_proof') return <ProofForm controller={controller} onProved={onProved} />;
  if (value.kind === 'offline') return <Card title={t('bn.title')}><Body muted>{t('bn.needs_connection')}</Body><Button label={t('bn.retry')} secondary onPress={reload} /></Card>;
  if (value.kind === 'error') return <Body>{reasonText(t, value.code)}</Body>;
  return children(value.value);
}

function ProofForm({ controller, onProved }: { controller: BenefitsController; onProved: () => void }) {
  const { t, themeName } = useLook();
  const c = colours(themeName);
  const [password, setPassword] = useState('');
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const send = async () => {
    setBusy(true);
    try {
      const out = await controller.prove({ password });
      setPassword('');
      if (out.kind === 'ok') onProved();
      else if (out.kind === 'failed') setMessage(t('bn.proof.failed'));
      else if (out.kind === 'offline') setMessage(t('bn.needs_connection'));
      else if (out.kind === 'refused') setMessage(reasonText(t, out.code));
    } finally {
      setBusy(false);
    }
  };
  return (
    <Card title={t('bn.proof.title')}>
      <Body>{t('bn.proof.why')}</Body>
      <TextInput accessibilityLabel={t('bn.proof.password')} placeholder={t('bn.proof.password')} value={password} onChangeText={setPassword} secureTextEntry autoCapitalize="none" autoCorrect={false}
        style={[styles.input, { borderColor: c.colorBorder, color: c.colorText }]} />
      <Button label={t('bn.proof.confirm')} busy={busy} onPress={() => void send()} />
      {message ? <Body>{message}</Body> : null}
    </Card>
  );
}

// ------------------------------------------------------------------ benefits
function Benefits({ controller, proven, onProved }: { controller: BenefitsController; proven: number; onProved: () => void }) {
  const { value, reload } = useLoaded(() => controller.benefits(), [controller, proven]);
  return <Gate value={value} reload={reload} onProved={onProved} controller={controller}>{(b) => <BenefitsBody benefits={b} />}</Gate>;
}

function BenefitsBody({ benefits }: { benefits: MyBenefits }) {
  const { t } = useLook();
  return (
    <View style={styles.gap}>
      <Card title={t('bn.plans.title')}>
        {benefits.enrolments.length === 0 ? <Body muted>{t('bn.plans.none')}</Body> : benefits.enrolments.map((e) => <EnrolmentLine key={e.id} row={e} />)}
      </Card>
      <Card title={t('bn.claims.title')}>
        {benefits.claims.length === 0 ? <Body muted>{t('bn.claims.none')}</Body> : benefits.claims.map((c) => <ClaimLine key={c.id} row={c} />)}
        <Body muted>{t('bn.claims.web_note')}</Body>
      </Card>
    </View>
  );
}

function EnrolmentLine({ row }: { row: BenefitEnrolment }) {
  const { t, language } = useLook();
  return (
    <View style={styles.item} accessible>
      <Body>{pick(row.planName, language, row.planKind)}</Body>
      <Body muted>{[row.provider, row.coverageLevel, row.policyNumber ? t('bn.policy_no', { number: row.policyNumber }) : null].filter((x): x is string => x !== null).join(' · ')}</Body>
      <Body muted>{row.validTo ? t('bn.valid_range', { from: dayOf(language, row.validFrom), to: dayOf(language, row.validTo) }) : t('bn.valid_from', { from: dayOf(language, row.validFrom) })}</Body>
      {row.covered.length > 0 ? <Body muted>{t('bn.covered', { names: row.covered.map((c) => [c.name, c.relation].filter((x): x is string => x !== null).join(' ')).join(', ') })}</Body> : null}
      <Body muted>{t('bn.premium')}</Body>
      <Amount value={row.employeePremium} currency={row.currencyCode} />
    </View>
  );
}

function ClaimLine({ row }: { row: BenefitClaim }) {
  const { t, language } = useLook();
  const chip = claimChip(row.status);
  return (
    <View style={styles.item} accessible>
      <Body>{pick(row.planName, language)}</Body>
      <Body muted>{`${dayOf(language, row.claimDate)}${row.patient ? ` · ${row.patient}` : ''}`}</Body>
      <Chip label={textOf(t, `bn.claim.${chip.code}`, 'bn.claim.other')} tone={chip.tone} />
      <Body muted>{t('bn.claimed')}</Body>
      <Amount value={row.amountClaimed} currency={row.currencyCode} />
      {row.amountApproved !== null ? <View><Body muted>{t('bn.approved')}</Body><Amount value={row.amountApproved} currency={row.currencyCode} /></View> : null}
    </View>
  );
}

// ------------------------------------------------------------------ tax declarations
function Tax({ controller, proven, onProved }: { controller: BenefitsController; proven: number; onProved: () => void }) {
  const { value, reload } = useLoaded(() => controller.declarations(), [controller, proven]);
  return <Gate value={value} reload={reload} onProved={onProved} controller={controller}>{(d) => <TaxBody data={d} controller={controller} onChanged={reload} />}</Gate>;
}

function TaxBody({ data, controller, onChanged }: { data: MyDeclarations; controller: BenefitsController; onChanged: () => void }) {
  const { t } = useLook();
  if (data.declarations.length === 0) return <Card title={t('bn.tax.title')}><Body muted>{t('bn.tax.none')}</Body><Body muted>{t('bn.tax.web_note')}</Body></Card>;
  return (
    <View style={styles.gap}>
      {data.declarations.map((d) => <DeclarationCard key={d.id} declaration={d} employmentId={data.employmentId} controller={controller} onChanged={onChanged} />)}
      <Body muted>{t('bn.tax.web_note')}</Body>
    </View>
  );
}

function DeclarationCard({ declaration, employmentId, controller, onChanged }: { declaration: TaxDeclaration; employmentId: string; controller: BenefitsController; onChanged: () => void }) {
  const { t, language } = useLook();
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const chip = declarationChip(declaration.status);
  const submit = async () => {
    setBusy(true);
    try {
      const out = await controller.submit(declaration.taxYear, employmentId || null);
      if (out.kind === 'done') onChanged();
      else if (out.kind === 'offline') setMessage(t('bn.needs_connection'));
      else if (out.kind === 'refused') setMessage(reasonText(t, out.code));
    } finally {
      setBusy(false);
    }
  };
  return (
    <Card title={t('bn.tax.year', { year: String(declaration.taxYear) })}>
      <Chip label={textOf(t, `bn.decl.${chip.code}`, 'bn.decl.other')} tone={chip.tone} />
      {declaration.submittedAt ? <Body muted>{t('bn.tax.submitted', { day: dayOf(language, declaration.submittedAt) })}</Body> : null}
      {declaration.status === 'rejected' && declaration.rejectReason ? <Body>{declaration.rejectReason}</Body> : null}
      {declaration.lines.length === 0 ? <Body muted>{t('bn.tax.no_lines')}</Body> : declaration.lines.map((l) => (
        <View key={l.id} style={styles.item} accessible>
          <Body>{l.kind}</Body>
          <Body muted>{t('bn.declared')}</Body>
          <Amount value={l.declaredAmount} currency={null} />
          {l.verifiedAmount !== null ? <View><Body muted>{t('bn.verified')}</Body><Amount value={l.verifiedAmount} currency={null} /></View> : null}
          <Body muted>{textOf(t, `bn.line.${l.status}`, 'bn.line.other')}{l.reason ? ` · ${l.reason}` : ''}</Body>
          <Body muted>{t('bn.tax.files', { count: String(l.files) })}</Body>
        </View>
      ))}
      {declaration.status === 'draft' && declaration.lines.length > 0 ? <Button label={t('bn.tax.submit')} busy={busy} onPress={() => void submit()} /> : null}
      {message ? <Body>{message}</Body> : null}
    </Card>
  );
}

const styles = StyleSheet.create({
  gap: { gap: theme.scale.space3 },
  row: { flexDirection: 'row', alignItems: 'center', gap: theme.scale.space2, flexWrap: 'wrap' },
  item: { gap: theme.scale.space1, paddingVertical: theme.scale.space2 },
  input: { minHeight: theme.density.comfortable.touchTarget, borderWidth: theme.scale.borderWidth, borderRadius: theme.scale.radiusControl, paddingHorizontal: theme.scale.space3, fontSize: theme.scale.fontSizeMd },
});
