// Config plugin (slice S1.81e, R-2272): a package built without the work-time trail (`ERP_WITHOUT_TRAILS=1`, or a private build that does not name it) has neither its service nor its
// `FOREGROUND_SERVICE_LOCATION` permission (`FOREGROUND_SERVICE` alone also belongs to Android's background-work library and stays; it takes no position). The function itself is left out by scripts/features.mjs, with the same choice.
const { withAndroidManifest, AndroidConfig } = require('expo/config-plugins');

const withoutTrails = (env) => env.ERP_WITHOUT_TRAILS === '1' || (env.ERP_DISTRIBUTION === 'private' && !!env.ERP_FEATURES?.trim() && !env.ERP_FEATURES.split(',').some((c) => c.trim() === 'trails'));

module.exports = function erpTrail(config) {
  if (!withoutTrails(process.env)) return config;
  return withAndroidManifest(config, (c) => {
    const { manifest } = c.modResults;
    manifest.$['xmlns:tools'] = 'http://schemas.android.com/tools';
    const gone = (name) => ({ $: { 'android:name': name, 'tools:node': 'remove' } });
    manifest['uses-permission'] = [...(manifest['uses-permission'] ?? []), gone('android.permission.FOREGROUND_SERVICE_LOCATION')];
    const application = AndroidConfig.Manifest.getMainApplicationOrThrow(c.modResults);
    application.service = [...(application.service ?? []), gone('expo.modules.erptrail.TrailService')];
    return c;
  });
};
module.exports.withoutTrails = withoutTrails;
