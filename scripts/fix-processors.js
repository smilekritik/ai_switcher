const fs = require('fs');
const path = require('path');

const projectRoot = path.resolve('C:/2026/tof/tof-datamine-site');
const procDir = path.join(projectRoot, 'pipeline', 'processors');

// 1. Fix build-matrices.js
const matricesPath = path.join(procDir, 'build-matrices.js');
let matricesCode = fs.readFileSync(matricesPath, 'utf8');
matricesCode = matricesCode.replace(
  /const icon = imageCopier\.copyAsset\('matrices', suit\.SuitIcon\) \|\| imageCopier\.copyAsset\('matrices', suit\.SuitIconTemp\) \|\| extractIconFilename\(suit\.SuitIcon\) \|\| extractIconFilename\(suit\.SuitIconTemp\) \|\| '';/g,
  "const icon = imageCopier.copyAsset('matrices', suit.SuitIcon) || imageCopier.copyAsset('matrices', suit.SuitIconTemp) || '';"
);
matricesCode = matricesCode.replace(
  /const remouldIcon = imageCopier\.copyAsset\('matrices', suit\.SuitRemouldIcon\) \|\| extractIconFilename\(suit\.SuitRemouldIcon\) \|\| '';/g,
  "const remouldIcon = imageCopier.copyAsset('matrices', suit.SuitRemouldIcon) || '';"
);
matricesCode = matricesCode.replace(
  /const icon = imageCopier\.copyAsset\('matrices', row\.ItemIcon\) \|\| extractIconFilename\(row\.ItemIcon\) \|\| '';/g,
  "const icon = imageCopier.copyAsset('matrices', row.ItemIcon) || '';"
);
fs.writeFileSync(matricesPath, matricesCode, 'utf8');
console.log('Fixed build-matrices.js');

// 2. Fix build-outfits.js
const outfitsPath = path.join(procDir, 'build-outfits.js');
let outfitsCode = fs.readFileSync(outfitsPath, 'utf8');
outfitsCode = outfitsCode.replace(
  /const icon = imageCopier\.copyAsset\('outfits', row\.Icon\) \|\| imageCopier\.copyAsset\('outfits', row\.Painting\) \|\| imageCopier\.copyAsset\('outfits', row\.CardImage\) \|\| extractIconFilename\(row\.Icon\) \|\| extractIconFilename\(row\.Painting\) \|\| extractIconFilename\(row\.CardImage\) \|\| '';/g,
  "const icon = imageCopier.copyAsset('outfits', row.Icon) || imageCopier.copyAsset('outfits', row.Painting) || imageCopier.copyAsset('outfits', row.CardImage) || undefined;"
);
outfitsCode = outfitsCode.replace(
  /const painting = imageCopier\.copyAsset\('outfits', row\.Painting\) \|\| imageCopier\.copyAsset\('outfits', row\.GrayPainting\) \|\| extractIconFilename\(row\.Painting\) \|\| extractIconFilename\(row\.GrayPainting\) \|\| '';/g,
  "const painting = imageCopier.copyAsset('outfits', row.Painting) || imageCopier.copyAsset('outfits', row.GrayPainting) || undefined;"
);
fs.writeFileSync(outfitsPath, outfitsCode, 'utf8');
console.log('Fixed build-outfits.js');

// 3. Fix build-pets.js
const petsPath = path.join(procDir, 'build-pets.js');
let petsCode = fs.readFileSync(petsPath, 'utf8');
petsCode = petsCode.replace(
  /const icon = extractIconFilename\(row\.ItemIcon\);/g,
  "const icon = imageCopier.copyAsset('pets', row.ItemIcon) || undefined;"
);
fs.writeFileSync(petsPath, petsCode, 'utf8');
console.log('Fixed build-pets.js');

// 4. Fix build-simulacra.js
const simulacraPath = path.join(procDir, 'build-simulacra.js');
let simulacraCode = fs.readFileSync(simulacraPath, 'utf8');
simulacraCode = simulacraCode.replace(
  /const resolvedAvatar = imageCopier\.copyAsset\('simulacra', meta\.avatar\) \|\| meta\.avatar;/g,
  "const resolvedAvatar = imageCopier.copyAsset('simulacra', meta.avatar) || '';"
);
simulacraCode = simulacraCode.replace(
  /const resolvedCard = imageCopier\.copyAsset\('simulacra', meta\.card\) \|\| meta\.card;/g,
  "const resolvedCard = imageCopier.copyAsset('simulacra', meta.card) || '';"
);
simulacraCode = simulacraCode.replace(
  /const resolvedIcon = imageCopier\.copyAsset\('simulacra', meta\.icon\) \|\| meta\.icon;/g,
  "const resolvedIcon = imageCopier.copyAsset('simulacra', meta.icon) || '';"
);
fs.writeFileSync(simulacraPath, simulacraCode, 'utf8');
console.log('Fixed build-simulacra.js');

// 5. Fix build-other-content.js
const otherPath = path.join(procDir, 'build-other-content.js');
let otherCode = fs.readFileSync(otherPath, 'utf8');
if (!otherCode.includes("const ImageCopier = require('./image-copier');")) {
  otherCode = "const ImageCopier = require('./image-copier');\n" + otherCode;
}
otherCode = otherCode.replace(
  /const outDir = path\.join\(projectRoot, 'datamine', 'other-content', 'data'\);/g,
  "const outDir = path.join(projectRoot, 'datamine', 'other-content', 'data');\n  const imageCopier = new ImageCopier(rawDir, projectRoot);"
);
otherCode = otherCode.replace(
  /image: def\.image,/g,
  "image: imageCopier.copyAsset('other-content', def.image) || '',"
);
otherCode = otherCode.replace(
  /image: b\.image,/g,
  "image: imageCopier.copyAsset('other-content', b.image) || '',"
);
fs.writeFileSync(otherPath, otherCode, 'utf8');
console.log('Fixed build-other-content.js');

// 6. Fix build-space-support.js
const spacePath = path.join(procDir, 'build-space-support.js');
let spaceCode = fs.readFileSync(spacePath, 'utf8');
if (!spaceCode.includes("const ImageCopier = require('./image-copier');")) {
  spaceCode = "const ImageCopier = require('./image-copier');\n" + spaceCode;
}
spaceCode = spaceCode.replace(
  /const outDir = path\.join\(projectRoot, 'datamine', 'gear', 'data'\);/g,
  "const outDir = path.join(projectRoot, 'datamine', 'gear', 'data');\n  const imageCopier = new ImageCopier(rawDir, projectRoot);"
);
spaceCode = spaceCode.replace(
  /bg_icon: row\.SystemLevelBg\?\.AssetPathName/g,
  "bg_icon: imageCopier.copyAsset('gear', row.SystemLevelBg) || undefined"
);
spaceCode = spaceCode.replace(
  /icon: row\.ModuleIcon\?\.AssetPathName/g,
  "icon: imageCopier.copyAsset('gear', row.ModuleIcon) || undefined"
);
fs.writeFileSync(spacePath, spaceCode, 'utf8');
console.log('Fixed build-space-support.js');
