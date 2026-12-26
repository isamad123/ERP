// The pnpm workspace links packages/*: Metro must follow the links and look in the workspace's node_modules.
const { getDefaultConfig } = require('expo/metro-config');
const path = require('path');
const { leftOut } = require('./left-out');

const root = path.resolve(__dirname, '../..');
const config = getDefaultConfig(__dirname);
config.watchFolders = [root];
config.resolver.nodeModulesPaths = [path.join(__dirname, 'node_modules'), path.join(root, 'node_modules')];
// S1.78c item 6 (CR-171): the text catalogues are asset files read at start, not modules compiled into the Hermes bundle.
config.resolver.assetExts = [...config.resolver.assetExts, 'catalog'];
// S1.71c, S1.76a, S1.81e: a release leaves out what a library's front door brings along and the app never asks for (left-out.js says what and why, and how it is checked).
const resolve = config.resolver.resolveRequest;
config.resolver.resolveRequest = (context, name, platform) => {
  if (!context.dev && leftOut(context.originModulePath, name)) return { type: 'empty' };
  return (resolve ?? context.resolveRequest)(context, name, platform);
};
module.exports = config;
