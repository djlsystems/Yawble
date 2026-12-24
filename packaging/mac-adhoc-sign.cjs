// electron-builder afterPack hook. macOS only: with no Developer ID (unsigned dev build), ad-hoc sign every
// Mach-O we add under Contents/Resources, then the whole bundle. Apple silicon refuses to run unsigned code,
// and repackaging Electron (new Info.plist, new name) breaks the signature it shipped with.
// The files' old signatures are removed first (mac-signatures.cjs), and each file is verified by itself afterwards.
const path = require('node:path');
const mac = require('./mac-signatures.cjs');

/** Ad-hoc signs the packed app at `app`. `codesign` is injectable for tests. */
function adhocSign(app, { codesign = mac.realCodesign } = {}) {
  const { removed, alreadyUnsigned } = mac.removeSignatures(app, { codesign });
  console.log(`> removed the signature of ${removed} Mach-O file(s) under core and bin (${alreadyUnsigned} had none)`);
  mac.signAdhoc(app, { codesign });
  mac.runCodesign(codesign, ['--verify', '--deep', '--strict', '--verbose=2', app], app);
  mac.verifyFiles(app, { codesign });
}

exports.adhocSign = adhocSign;
exports.default = async function adhocSignHook(context) {
  if (context.electronPlatformName !== 'darwin') return;
  adhocSign(path.join(context.appOutDir, `${context.packager.appInfo.productFilename}.app`));
};
