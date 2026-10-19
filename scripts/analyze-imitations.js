const fs = require('fs');
const path = require('path');

const root = path.resolve('C:/2026/tof/tof-datamine-site');
const rawDir = path.join(root, 'tof-fast-datamine', 'raw_exports');

function readJsonFile(filePath) {
  if (!fs.existsSync(filePath)) return null;
  const raw = fs.readFileSync(filePath, 'utf8').replace(/^\uFEFF/, '').trim();
  return JSON.parse(raw);
}

const dtImitationPath = path.join(rawDir, 'Hotta', 'Content', 'Resources', 'CoreBlueprints', 'DataTable', 'Fashion', 'DT_Imitation.json');
const raw = readJsonFile(dtImitationPath);
const rows = raw[0]?.Rows || raw.Rows || raw;

const locEnPath = path.join(rawDir, 'Hotta', 'Content', 'ResourcesOverSea', 'Localization', 'Game', 'en', 'Game.json');
const locRuPath = path.join(rawDir, 'Hotta', 'Content', 'ResourcesOverSea', 'Localization', 'Game', 'ru', 'Game.json');

function flattenLocres(rawLocres) {
  if (!rawLocres) return {};
  const flat = {};
  for (const [ns, entries] of Object.entries(rawLocres)) {
    if (typeof entries === 'object' && entries !== null) {
      for (const [key, val] of Object.entries(entries)) {
        flat[key] = val;
        flat[`${ns}::${key}`] = val;
      }
    }
  }
  return flat;
}

const locEn = flattenLocres(readJsonFile(locEnPath));
const locRu = flattenLocres(readJsonFile(locRuPath));

function resolveFText(ftext, locDict) {
  if (!ftext) return '';
  if (typeof ftext === 'string') return ftext;
  if (ftext.Key && locDict[ftext.Key]) return locDict[ftext.Key];
  if (ftext.TableId && ftext.Key && locDict[`${ftext.TableId}::${ftext.Key}`]) return locDict[`${ftext.TableId}::${ftext.Key}`];
  if (ftext.LocalizedString) return ftext.LocalizedString;
  if (ftext.SourceString) return ftext.SourceString;
  return '';
}

const parsed = [];
for (const [id, r] of Object.entries(rows)) {
  const nameEn = resolveFText(r.Name, locEn);
  const nameRu = resolveFText(r.Name, locRu);
  const weaponId = r.WeaponId;
  const rarity = r.Rarity;
  const isUp = r.bIsUp;
  const isAdvance = r.bAdvanceImitation;

  parsed.push({
    id,
    nameEn: nameEn || r.Name?.SourceString || id,
    nameRu: nameRu || nameEn || id,
    weaponId,
    rarity,
    isAdvance
  });
}

console.log(`Total parsed imitations: ${parsed.length}`);
console.log('Sample parsed entries (first 30):');
parsed.slice(0, 30).forEach(p => console.log(`[${p.id}] ${p.nameEn} (${p.nameRu}) | Weapon: ${p.weaponId} | Rarity: ${p.rarity} | Advance: ${p.isAdvance}`));

// Deduplicate or group if advance imitations exist
const baseImitations = parsed.filter(p => !p.isAdvance && p.weaponId);
console.log(`Base imitations with weapons: ${baseImitations.length}`);
