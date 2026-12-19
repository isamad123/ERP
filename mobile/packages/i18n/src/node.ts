// Installs the shipped catalogues under Node (S1.78c item 6, CR-171): the Jest setup and the contract harness read the same generated files the app ships as assets
// (`src/generated/{en,ur}.catalog`, written by scripts/catalogues.mjs). Never imported by the app itself (it has no file system path to its own package).
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { installCatalogue } from './index.ts';
import type { Language } from './index.ts';

export const SHIPPED_LANGUAGES: readonly Language[] = ['en', 'ur'];

/** The path of one language's shipped catalogue file. */
export function catalogueFile(language: Language): string {
  return join(__dirname, 'generated', `${language}.catalog`);
}

export function installShippedCatalogues(): void {
  for (const language of SHIPPED_LANGUAGES) installCatalogue(language, JSON.parse(readFileSync(catalogueFile(language), 'utf8')));
}
