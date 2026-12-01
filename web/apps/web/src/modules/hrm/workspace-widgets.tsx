// The home page tiles of the HR and payroll workspaces (slice S1.26b; FR-HRM-SSP-03): how many items wait, with a link. One page of one item is asked for, so the tile costs a few hundred bytes.
import { useQuery } from '@tanstack/react-query';
import { LayoutGrid, ListChecks } from 'lucide-react';
import { Link } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { teamApi, type WorkspaceCode } from '../../api/team';
import './workspace-messages';

function Tile({ code, href }: { code: WorkspaceCode; href: string }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const answer = useQuery({ queryKey: ['hrm', 'workspace', code, 'tile'], queryFn: ({ signal }) => teamApi.workspace(code, { pageSize: 1 }, signal), retry: false });
  if (!answer.data) return null;
  const Icon = code === 'hr' ? LayoutGrid : ListChecks;
  const count = answer.data.total;
  return (
    <li className="erp-tile">
      <Icon size={24} aria-hidden="true" />
      <h2>{count > 0 ? t(`ws.tile.${code}` as 'ws.tile.hr', { count: formatInteger(count, numbers), n: count }) : t(`ws.tile.${code}.none` as 'ws.tile.hr.none')}</h2>
      <Link href={href}>{t('ws.tile.open')}</Link>
    </li>
  );
}

export const HrWorkspaceWidget = () => <Tile code="hr" href="/people/workspace" />;
export const PayrollWorkspaceWidget = () => <Tile code="payroll" href="/payroll/workspace" />;
