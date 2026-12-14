// Config plugin (S1.65a, R-813): expo-camera's document scanner is on by default and pulls Google Play services and ML Kit into the app, which are not
// permissive open-source licences (D-09). The photo capture the app needs does not use it, so it is switched off in gradle.properties; expo-camera's own
// plugin switches off barcode scanning. `scripts/native-check.mjs` fails the build if a Google group returns.
const { withGradleProperties } = require('expo/config-plugins');

module.exports = function noGoogleScanners(config) {
  return withGradleProperties(config, (c) => {
    const key = 'expo.camera.document-scanner-enabled';
    c.modResults = c.modResults.filter((item) => !(item.type === 'property' && item.key === key));
    c.modResults.push({ type: 'property', key, value: 'false' });
    return c;
  });
};
