// Config plugin (S1.65c, R-772): `expo-application` (a dependency of expo-notifications) brings the Google Play Install Referrer library, a Google component outside the
// push exception (D-09). The app never asks for the install referrer, so the library is left out of every runtime classpath (it stays on the compile classpath, which
// expo-application needs to build). `scripts/native-check.mjs` fails the build if the group returns.
const { withProjectBuildGradle } = require('expo/config-plugins');

const MARK = '// erp: no install referrer';

module.exports = function noInstallReferrer(config) {
  return withProjectBuildGradle(config, (c) => {
    if (!c.modResults.contents.includes(MARK)) {
      c.modResults.contents += `\n${MARK}\nallprojects {\n  configurations.configureEach {\n    if (name.endsWith('RuntimeClasspath')) {\n      exclude group: 'com.android.installreferrer'\n    }\n  }\n}\n`;
    }
    return c;
  });
};
