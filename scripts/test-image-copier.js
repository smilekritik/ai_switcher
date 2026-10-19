const fs = require('fs');
const path = require('path');

const root = path.resolve('C:/2026/tof/tof-datamine-site');
const rawDir = path.join(root, 'tof-fast-datamine', 'raw_exports');

// Let's inspect all PNG files in raw_exports
const allPngs = [];
function walk(dir) {
  try {
    const entries = fs.readdirSync(dir, { withFileTypes: true });
    for (const e of entries) {
      const full = path.join(dir, e.name);
      if (e.isFile() && e.name.toLowerCase().endsWith('.png')) {
        allPngs.push(full);
      } else if (e.isDirectory()) {
        walk(full);
      }
    }
  } catch {}
}

walk(rawDir);
console.log(`Total PNGs found in raw_exports (unlimited depth): ${allPngs.length}`);

// Sample of filenames
const leaves = allPngs.map(p => path.basename(p));
console.log('Sample leaves (first 30):', leaves.slice(0, 30));

// Check specifically for Weapon, Avatar, Matrix, Outfit, Pet icons
const weaponPngs = allPngs.filter(p => p.toLowerCase().includes('weapon'));
console.log(`Weapon PNGs: ${weaponPngs.length}`);
if (weaponPngs.length > 0) console.log('Sample weapon PNGs:', weaponPngs.slice(0, 10).map(p => path.basename(p)));

const avatarPngs = allPngs.filter(p => p.toLowerCase().includes('avatar') || p.toLowerCase().includes('imitation'));
console.log(`Avatar/Imitation PNGs: ${avatarPngs.length}`);
if (avatarPngs.length > 0) console.log('Sample avatar PNGs:', avatarPngs.slice(0, 10).map(p => path.basename(p)));

const matrixPngs = allPngs.filter(p => p.toLowerCase().includes('matrix') || p.toLowerCase().includes('suit') || p.toLowerCase().includes('tips_'));
console.log(`Matrix/Tips PNGs: ${matrixPngs.length}`);
if (matrixPngs.length > 0) console.log('Sample matrix PNGs:', matrixPngs.slice(0, 10).map(p => path.basename(p)));
