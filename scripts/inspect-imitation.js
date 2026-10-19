const fs = require('fs');
const path = require('path');

const root = path.resolve('C:/2026/tof/tof-datamine-site');
const rawDir = path.join(root, 'tof-fast-datamine', 'raw_exports');

const dtImitationFile = path.join(rawDir, 'Hotta', 'Content', 'Resources', 'CoreBlueprints', 'DataTable', 'Fashion', 'DT_Imitation.json');
const raw = JSON.parse(fs.readFileSync(dtImitationFile, 'utf8'));
const rows = raw[0]?.Rows || raw.Rows || raw;

console.log(`Total rows in DT_Imitation: ${Object.keys(rows).length}`);
const sampleKeys = Object.keys(rows).slice(0, 10);
console.log('Sample DT_Imitation keys:', sampleKeys);

const sample = rows[sampleKeys[0]];
console.log('Sample DT_Imitation row fields:', Object.keys(sample));
console.log('Sample DT_Imitation row details:', {
  ImitationName: sample.ImitationName,
  ImitationSex: sample.ImitationSex,
  ImitationQuality: sample.ImitationQuality,
  ImitationAvatar: sample.ImitationAvatar,
  ImitationCard: sample.ImitationCard,
  ImitationPainting: sample.ImitationPainting,
  WeaponId: sample.WeaponId,
  ImitationWeapon: sample.ImitationWeapon,
  ImitationElement: sample.ImitationElement
});
