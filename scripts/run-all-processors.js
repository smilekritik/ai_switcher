const { execSync } = require('child_process');
const path = require('path');
const fs = require('fs');

const projectRoot = path.resolve('C:/2026/tof/tof-datamine-site');
const procDir = path.join(projectRoot, 'pipeline', 'processors');
const rawDir = path.join(projectRoot, 'tof-fast-datamine', 'raw_exports');

const processors = [
  'build-simulacra.js',
  'build-matrices.js',
  'build-relics.js',
  'build-outfits.js',
  'build-pets.js',
  'build-bestiary.js',
  'build-void-rift.js',
  'build-extreme-trial.js',
  'build-bygone.js',
  'build-other-content.js',
  'build-donation.js',
  'build-space-support.js',
  'build-gear-rolls.js',
  'build-gear-enhance.js',
  'build-suppressors.js',
  'build-enemies.js',
  'build-buffs.js',
  'build-multype-extra.js'
];

for (const proc of processors) {
  const scriptPath = path.join(procDir, proc);
  if (!fs.existsSync(scriptPath)) {
    console.log(`Skipping non-existent: ${proc}`);
    continue;
  }
  console.log(`Running ${proc}...`);
  try {
    const out = execSync(`node "${scriptPath}" --raw-dir="${rawDir}" --project-root="${projectRoot}"`, {
      cwd: projectRoot,
      encoding: 'utf8'
    });
    console.log(`[${proc} OK]`, out.split('\n').filter(l => l.trim()).slice(-3).join('\n'));
  } catch (err) {
    console.error(`[${proc} ERROR]:`, err.message);
  }
}
console.log('Finished running all processors.');
