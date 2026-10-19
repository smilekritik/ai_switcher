const fs = require('fs');
const path = require('path');

const projectRoot = path.resolve('C:/2026/tof/tof-datamine-site');
const srcDir = path.join(projectRoot, 'datamine', 'bestiary', 'assets');
const destDir = path.join(projectRoot, 'tof-fast-datamine', 'dist_datamine_bundle', 'datamine', 'bestiary', 'assets');

function copyRecursiveSync(src, dest) {
  const exists = fs.existsSync(src);
  const stats = exists && fs.statSync(src);
  const isDirectory = exists && stats.isDirectory();
  if (isDirectory) {
    if (!fs.existsSync(dest)) fs.mkdirSync(dest, { recursive: true });
    fs.readdirSync(src).forEach((childItemName) => {
      copyRecursiveSync(path.join(src, childItemName), path.join(dest, childItemName));
    });
  } else {
    fs.copyFileSync(src, dest);
  }
}

if (fs.existsSync(srcDir)) {
  copyRecursiveSync(srcDir, destDir);
  console.log('Successfully copied bestiary assets to dist_datamine_bundle');
}

// Update build-bestiary.js
const bestiaryProc = path.join(projectRoot, 'pipeline', 'processors', 'build-bestiary.js');
let code = fs.readFileSync(bestiaryProc, 'utf8');
const targetStr = `      if (!fs.existsSync(dest) && fs.statSync(src).isFile()) {
        fs.copyFileSync(src, dest);
      }`;
const replaceStr = `      if (!fs.existsSync(dest) && fs.statSync(src).isFile()) {
        fs.copyFileSync(src, dest);
      }
      const distDest = path.join(projectRoot, 'tof-fast-datamine', 'dist_datamine_bundle', 'datamine', 'bestiary', 'assets', 'monsters', f);
      if (fs.existsSync(path.dirname(distDest)) && !fs.existsSync(distDest) && fs.statSync(src).isFile()) {
        fs.copyFileSync(src, distDest);
      }`;

if (code.includes(targetStr)) {
  code = code.replace(targetStr, replaceStr);
  fs.writeFileSync(bestiaryProc, code, 'utf8');
  console.log('Updated build-bestiary.js with bundle copy support');
}
