const fs = require('fs');
const path = require('path');

const projectRoot = path.resolve('C:/2026/tof/tof-datamine-site');
const procDir = path.join(projectRoot, 'pipeline', 'processors');

// 1. Fix build-suppressors.js
const suppPath = path.join(procDir, 'build-suppressors.js');
let suppCode = fs.readFileSync(suppPath, 'utf8');
if (!suppCode.includes("const ImageCopier = require('./image-copier');")) {
  suppCode = "const ImageCopier = require('./image-copier');\n" + suppCode;
}
suppCode = suppCode.replace(
  /const outDir = path\.join\(projectRoot, 'datamine', 'gear', 'data'\);/g,
  "const outDir = path.join(projectRoot, 'datamine', 'gear', 'data');\n  const imageCopier = new ImageCopier(rawDir, projectRoot);"
);
suppCode = suppCode.replace(
  /icon: row\.SignIcon\?\.AssetPathName \|\| undefined/g,
  "icon: imageCopier.copyAsset('gear', row.SignIcon) || undefined"
);
fs.writeFileSync(suppPath, suppCode, 'utf8');
console.log('Fixed build-suppressors.js');

// 2. Fix build-matrices.js weapon carrier icons
const matPath = path.join(procDir, 'build-matrices.js');
let matCode = fs.readFileSync(matPath, 'utf8');
matCode = matCode.replace(
  /let icon = '';\s+const ref = wRow\.ItemLargeIcon\?\.AssetPathName \|\| wRow\.WeaponIconForMatrix\?\.AssetPathName;\s+if \(ref && ref !== 'None'\) \{\s+const filename = path\.basename\(ref\.split\('\.'\)\[0\]\);\s+icon = `assets\/weapons\/\${filename}\.png`;\s+\}/g,
  "const ref = wRow.ItemLargeIcon?.AssetPathName || wRow.WeaponIconForMatrix?.AssetPathName;\n    const icon = imageCopier.copyAsset('matrices', ref, 'weapons') || imageCopier.copyAsset('matrices', ref) || '';"
);
fs.writeFileSync(matPath, matCode, 'utf8');
console.log('Fixed build-matrices.js weapon icons');
