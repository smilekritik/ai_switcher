const fs = require('fs');
const path = require('path');

const root = path.resolve('C:/2026/tof/tof-datamine-site');
const rawDir = path.join(root, 'tof-fast-datamine', 'raw_exports');

function readJsonFile(filePath) {
  if (!fs.existsSync(filePath)) return null;
  const raw = fs.readFileSync(filePath, 'utf8').replace(/^\uFEFF/, '').trim();
  return JSON.parse(raw);
}

function getFilesRecursively(dir, predicate) {
  let results = [];
  if (!fs.existsSync(dir)) return results;
  const list = fs.readdirSync(dir);
  for (const file of list) {
    const fullPath = path.join(dir, file);
    const stat = fs.statSync(fullPath);
    if (stat && stat.isDirectory()) {
      results = results.concat(getFilesRecursively(fullPath, predicate));
    } else if (predicate(fullPath)) {
      results.push(fullPath);
    }
  }
  return results;
}

// 1. Load DT_Imitation
const dtImitationPath = path.join(rawDir, 'Hotta', 'Content', 'Resources', 'CoreBlueprints', 'DataTable', 'Fashion', 'DT_Imitation.json');
const dtImitationRaw = readJsonFile(dtImitationPath);
const imitationRows = dtImitationRaw?.[0]?.Rows || dtImitationRaw?.Rows || dtImitationRaw || {};

// 2. Load StaticWeaponDataTable
const weaponTablePath = path.join(rawDir, 'Hotta', 'Content', 'ResourcesOverSea', 'CoreBlueprints', 'DataTable', 'Weapon', 'StaticWeaponDataTable_Overseas.json');
const weaponTableRaw = readJsonFile(weaponTablePath);
const weaponRows = weaponTableRaw?.[0]?.Rows || weaponTableRaw?.Rows || weaponTableRaw || {};

// 3. Load EffectFigure files
const effectFiles = getFilesRecursively(rawDir, (p) => {
  const base = path.basename(p).toLowerCase();
  return base.includes('effectfigure') && base.endsWith('.json');
});

const effectFigures = {};
for (const ef of effectFiles) {
  const base = path.basename(ef, '.json').replace(/EffectFigure(_Overseas|_Oversea|_Normal|_MMO)?$/i, '');
  if (!base || base.toLowerCase() === 'common' || base.toLowerCase() === 'evaboss' || base.startsWith('Artifact') || base.startsWith('MonMatrix')) continue;
  effectFigures[base.toLowerCase()] = { file: ef, key: base };
}

console.log(`Imitation rows: ${Object.keys(imitationRows).length}`);
console.log(`Weapon rows: ${Object.keys(weaponRows).length}`);
console.log(`EffectFigure keys: ${Object.keys(effectFigures).length}`);
console.log('EffectFigure keys sample:', Object.keys(effectFigures));

// Cross-reference imitations with weapons
const roster = [];
for (const [imitationId, imRow] of Object.entries(imitationRows)) {
  if (!imRow || typeof imRow !== 'object') continue;
  // Ignore purely hidden/internal dummy records if any
  const weaponId = imRow.WeaponId;
  const wRow = weaponId ? (weaponRows[weaponId] || weaponRows[`${weaponId}_ssr`] || weaponRows[`${weaponId}_sr`]) : null;

  roster.push({
    imitationId,
    nameFText: imRow.Name,
    weaponId,
    hasWeapon: !!wRow,
    rarity: imRow.Rarity,
    painting: imRow.Painting?.AssetPathName || imRow.DescPainting?.AssetPathName,
    thumb: imRow.ThumbPainting?.AssetPathName
  });
}

console.log(`Total roster mapped from DT_Imitation: ${roster.length}`);
const withWeapon = roster.filter(r => r.hasWeapon || r.weaponId);
console.log(`Roster entries with weaponId: ${withWeapon.length}`);
console.log('Sample roster entries:', withWeapon.slice(0, 15));
