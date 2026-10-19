const fs = require('fs');
const path = require('path');

const root = path.resolve('C:/2026/tof/tof-datamine-site');
const rawDir = path.join(root, 'tof-fast-datamine', 'raw_exports');

const weaponTableFile = path.join(rawDir, 'Hotta', 'Content', 'ResourcesOverSea', 'CoreBlueprints', 'DataTable', 'Weapon', 'StaticWeaponDataTable_Overseas.json');
const raw = JSON.parse(fs.readFileSync(weaponTableFile, 'utf8'));
const rows = raw[0]?.Rows || raw.Rows || raw;

console.log(`Total weapons in table: ${Object.keys(rows).length}`);
const sampleKeys = Object.keys(rows).slice(0, 10);
console.log('Sample weapon keys:', sampleKeys);

const sample = rows[sampleKeys[0]];
console.log('Sample weapon row fields:', Object.keys(sample));
console.log('Sample weapon row details:', {
  ItemName: sample.ItemName,
  ItemQuality: sample.ItemQuality,
  WeaponType: sample.WeaponType,
  WeaponAttackTable: sample.WeaponAttackTable,
  WeaponEffect: sample.WeaponEffect,
  ItemLargeIcon: sample.ItemLargeIcon,
  ItemIcon: sample.ItemIcon,
  ImitationId: sample.ImitationId,
  MatrixSuitArray: sample.MatrixSuitArray
});
