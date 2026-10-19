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

const locFiles = getFilesRecursively(rawDir, (p) => p.endsWith('.json') && p.toLowerCase().includes('localization'));
console.log(`Loc files: ${locFiles.length}`);
locFiles.forEach(f => console.log(' - ' + path.relative(rawDir, f)));

// Load all EN and RU locres dictionaries
const locEn = {};
const locRu = {};

function mergeLocres(locObj, filePath) {
  const data = readJsonFile(filePath);
  if (!data) return;
  for (const [ns, entries] of Object.entries(data)) {
    if (typeof entries === 'object' && entries !== null) {
      for (const [k, v] of Object.entries(entries)) {
        if (typeof v === 'string') {
          locObj[k] = v;
          locObj[`${ns}::${k}`] = v;
          const cleanNs = ns.replace(/\\/g, '/');
          locObj[`${cleanNs}::${k}`] = v;
        }
      }
    }
  }
}

locFiles.filter(f => f.includes('/en/') || f.includes('\\en\\')).forEach(f => mergeLocres(locEn, f));
locFiles.filter(f => f.includes('/ru/') || f.includes('\\ru\\')).forEach(f => mergeLocres(locRu, f));

console.log(`Merged locEn keys: ${Object.keys(locEn).length}, locRu keys: ${Object.keys(locRu).length}`);

// Load DT_Imitation
const dtImitationPath = path.join(rawDir, 'Hotta', 'Content', 'Resources', 'CoreBlueprints', 'DataTable', 'Fashion', 'DT_Imitation.json');
const dtImitationRaw = readJsonFile(dtImitationPath);
const imitationRows = dtImitationRaw?.[0]?.Rows || dtImitationRaw?.Rows || dtImitationRaw || {};

// Load StaticWeaponDataTable
const weaponTablePath = path.join(rawDir, 'Hotta', 'Content', 'ResourcesOverSea', 'CoreBlueprints', 'DataTable', 'Weapon', 'StaticWeaponDataTable_Overseas.json');
const weaponTableRaw = readJsonFile(weaponTablePath);
const weaponRows = weaponTableRaw?.[0]?.Rows || weaponTableRaw?.Rows || weaponTableRaw || {};

function resolveFText(ftext, locDict) {
  if (!ftext) return '';
  if (typeof ftext === 'string') return ftext;
  if (ftext.Key && locDict[ftext.Key]) return locDict[ftext.Key];
  if (ftext.TableId && ftext.Key) {
    const cleanTable = ftext.TableId.replace(/\\/g, '/');
    if (locDict[`${cleanTable}::${ftext.Key}`]) return locDict[`${cleanTable}::${ftext.Key}`];
    const baseTable = path.basename(cleanTable, path.extname(cleanTable));
    if (locDict[`${baseTable}::${ftext.Key}`]) return locDict[`${baseTable}::${ftext.Key}`];
  }
  if (ftext.LocalizedString) return ftext.LocalizedString;
  if (ftext.SourceString) return ftext.SourceString;
  return '';
}

const baseImitations = Object.entries(imitationRows).filter(([id, r]) => !r.bAdvanceImitation && r.WeaponId);

console.log(`Analyzing ${baseImitations.length} base imitations:`);
const mapped = [];

for (const [id, r] of baseImitations) {
  const nameEn = resolveFText(r.Name, locEn) || r.Name?.SourceString || id;
  const nameRu = resolveFText(r.Name, locRu) || nameEn;

  const wKey = r.WeaponId;
  const wRow = weaponRows[wKey] || weaponRows[`${wKey}_ssr`] || weaponRows[`${wKey}_sr`];
  const wNameEn = wRow ? (resolveFText(wRow.ItemName, locEn) || wKey) : wKey;
  const wNameRu = wRow ? (resolveFText(wRow.ItemName, locRu) || wNameEn) : wNameEn;

  mapped.push({
    id,
    nameEn,
    nameRu,
    weaponKey: wKey,
    wNameEn,
    wNameRu,
    hasWRow: !!wRow
  });
}

console.table(mapped.slice(0, 30));
