// Jest setup (S1.78c item 6): the texts are no longer compiled in; every test starts with the shipped catalogue files installed, as the app has them after start.
import { installShippedCatalogues } from '../../packages/i18n/src/node.ts';

installShippedCatalogues();
