// The phone's reader of the shipped catalogue files (S1.78c item 6). importing a `.catalog` file gives an asset number (metro.config.js), never its text: the text is read
// at run time from the copy expo-asset makes of the embedded file, so the Hermes bundle carries none of it.
import { Asset } from 'expo-asset';
import { File } from 'expo-file-system';
import type { Language } from '@erp/mobile-i18n';
import enCatalogue from '@erp/mobile-i18n/src/generated/en.catalog';
import urCatalogue from '@erp/mobile-i18n/src/generated/ur.catalog';
import type { CatalogueReader } from './texts';

const FILES: Record<Language, number> = { en: enCatalogue, ur: urCatalogue };

export const phoneCatalogues: CatalogueReader = async (language) => {
  const asset = await Asset.fromModule(FILES[language]).downloadAsync();
  if (!asset.localUri) throw new Error(`catalogue ${language}: the file was not found in the package`);
  return new File(asset.localUri).text();
};
