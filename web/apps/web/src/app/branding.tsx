// The customer's public branding (slice S1.15a, FR-ADM-SEC-08): product name, logo address, login banner and terms notice, read
// without a sign-in from `GET /api/kernel/branding` for the sign-in screens and the top bar. When the server cannot be reached the
// standard product name is shown, so the sign-in page never fails because of its branding.
import { useEffect } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useLocaleSettings, useText } from '@erp/i18n';
import { readBranding } from '../api/branding';

export interface ShownBranding { productName: string; logoUrl: string | null; banner: string; terms: string }

const pickText = (texts: { en: string; ur: string } | undefined, language: string): string => (language === 'ur' && texts?.ur ? texts.ur : texts?.en ?? '');

export function useBranding(): ShownBranding {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const query = useQuery({ queryKey: ['kernel', 'branding'], queryFn: ({ signal }) => readBranding(signal), staleTime: 60_000, retry: false });
  const data = query.data;
  const accent = data?.colours?.accent ?? null;
  const accentText = data?.colours?.accentText ?? null;
  // S1.74a-r1 (R-1254): the accent pair reaches the light theme's primary colours through --brand-*; removed again when the customer clears it.
  useEffect(() => {
    const root = document.documentElement.style;
    if (accent && accentText) {
      root.setProperty('--brand-primary', accent);
      root.setProperty('--brand-on-primary', accentText);
    } else {
      root.removeProperty('--brand-primary');
      root.removeProperty('--brand-on-primary');
    }
  }, [accent, accentText]);
  return {
    // The standard name is the translatable web text; a customer's own name is shown as written.
    productName: data?.productName?.trim() && data.productName !== 'ERP' ? data.productName : t('product.name'),
    logoUrl: data?.logoUrl ?? null,
    banner: pickText(data?.banner, locale),
    terms: pickText(data?.terms, locale),
  };
}
