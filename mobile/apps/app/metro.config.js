// The pnpm workspace links packages/*: Metro must follow the links and look in the workspace's node_modules.
const { getDefaultConfig } = require('expo/metro-config');
const path = require('path');

const root = path.resolve(__dirname, '../..');
const config = getDefaultConfig(__dirname);
config.watchFolders = [root];
config.resolver.nodeModulesPaths = [path.join(__dirname, 'node_modules'), path.join(root, 'node_modules')];
// S1.78c item 6 (CR-171): the text catalogues are asset files read at start, not modules compiled into the Hermes bundle.
config.resolver.assetExts = [...config.resolver.assetExts, 'catalog'];
// S1.71c (R-1418 item 2, R-1741): expo-sqlite's database inspector asks for `expo/devtools` only while `__DEV__`, so a release never runs it; a production bundle leaves the module out.
const resolve = config.resolver.resolveRequest;
config.resolver.resolveRequest = (context, name, platform) => {
  if (!context.dev && name === 'expo/devtools') return { type: 'empty' };
  return (resolve ?? context.resolveRequest)(context, name, platform);
};
module.exports = config;
