const fs = require('fs');
const path = require('path');

const root = path.resolve('C:/2026/tof/tof-datamine-site');
const rawDir = path.join(root, 'tof-fast-datamine', 'raw_exports');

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

const allDataTables = getFilesRecursively(rawDir, (p) => p.endsWith('.json') && (p.includes('DataTable') || p.includes('EffectFigure')));
console.log(`Total DataTable/EffectFigure JSONs: ${allDataTables.length}`);

// Print table basenames
const names = allDataTables.map(p => path.basename(p));
console.log('Sample table names:', names.slice(0, 40));

// Check specifically for Imitation / Character / Weapon / Matrix tables
const relevant = allDataTables.filter(p => {
  const b = path.basename(p).toLowerCase();
  return b.includes('imitation') || b.includes('weapon') || b.includes('effectfigure') || b.includes('fashion') || b.includes('skill');
});
console.log(`Relevant tables (${relevant.length}):`);
relevant.forEach(p => console.log(' - ' + path.relative(rawDir, p)));
