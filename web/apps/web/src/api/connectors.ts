// Connector manager (S1.74d2, FR-ADM-INT-03): the shipped connectors, what is set up, the health checks and their log. No answer holds a secret.
import { requestJson } from './client';

export interface ConnectorEvent { code: string; connectorId: string | null; at: string; outcome: string; errorKey: string | null; requestedByName: string | null }
export interface ConnectorInstance { id: string | null; name: string | null; status: string; values: Record<string, string | null>; secretStored: boolean | null; lastRunAt: string | null; lastCheck: ConnectorEvent | null }
export interface ConnectorField { name: string; labelKey: string; type: string; required: boolean }
export interface Connector { code: string; nameKey: string; setBy: string; managePath: string | null; canCheck: boolean; fields: ConnectorField[]; instances: ConnectorInstance[] }
export interface ConnectorGroup { code: string; nameKey: string; connectors: Connector[] }

const BASE = '/api/itg/connector-catalogue';
const of = (id: string | null) => (id ? `?connectorId=${encodeURIComponent(id)}` : '');

export const connectorsApi = {
  catalogue: () => requestJson<ConnectorGroup[]>('GET', BASE),
  check: (code: string, id: string | null) => requestJson<unknown>('POST', `${BASE}/${code}/check${of(id)}`),
  events: (code: string, id: string | null) => requestJson<ConnectorEvent[]>('GET', `${BASE}/${code}/events${of(id)}`),
};
