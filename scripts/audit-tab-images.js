const fs = require('fs');
const path = require('path');

const root = path.resolve('C:/2026/tof/tof-datamine-site');
const datamineDir = path.join(root, 'datamine');

const tabs = [
  'bestiary',
  'simulacra',
  'matrices',
  'relics',
  'outfits',
  'pets',
  'void-rift',
  'final-trial',
  'bygone',
  'other-content',
  'donation',
  'gear'
];

const results = [];

function checkJsonForGamePaths(obj, tab, brokenUrls = [], validUrls = 0, rawGamePaths = []) {
  if (!obj) return { validUrls };

  if (typeof obj === 'string') {
    if (obj.startsWith('/Game/') || obj.includes('.TX_') || obj.includes('.Item_')) {
      rawGamePaths.push(obj);
    } else if (obj.startsWith('assets/') || obj.startsWith('./assets/')) {
      const cleanRel = obj.replace(/^\.\//, '');
      const fullPath = path.join(datamineDir, tab, cleanRel);
      if (fs.existsSync(fullPath)) {
        validUrls++;
      } else {
        brokenUrls.push({ rel: obj, full: fullPath });
      }
    }
  } else if (Array.isArray(obj)) {
    for (const item of obj) {
      const res = checkJsonForGamePaths(item, tab, brokenUrls, validUrls, rawGamePaths);
      validUrls = res.validUrls;
    }
  } else if (typeof obj === 'object') {
    for (const key of Object.keys(obj)) {
      const res = checkJsonForGamePaths(obj[key], tab, brokenUrls, validUrls, rawGamePaths);
      validUrls = res.validUrls;
    }
  }

  return { validUrls };
}

tabs.forEach((tab) => {
  const assetsDir = path.join(datamineDir, tab, 'assets');
  let assetCount = 0;
  if (fs.existsSync(assetsDir)) {
    const walk = (d) => {
      const entries = fs.readdirSync(d, { withFileTypes: true });
      for (const e of entries) {
        if (e.isFile()) assetCount++;
        else if (e.isDirectory()) walk(path.join(d, e.name));
      }
    };
    walk(assetsDir);
  }

  const dataDir = path.join(datamineDir, tab, 'data');
  let validUrls = 0;
  const brokenUrls = [];
  const rawGamePaths = [];

  if (fs.existsSync(dataDir)) {
    const jsonFiles = fs.readdirSync(dataDir).filter(f => f.endsWith('.json'));
    for (const f of jsonFiles) {
      try {
        const data = JSON.parse(fs.readFileSync(path.join(dataDir, f), 'utf8'));
        const res = checkJsonForGamePaths(data, tab, brokenUrls, validUrls, rawGamePaths);
        validUrls = res.validUrls;
      } catch (err) {
        console.error(`Error reading ${tab}/data/${f}:`, err.message);
      }
    }
  }

  results.push({
    tab,
    assetsExist: fs.existsSync(assetsDir),
    totalAssetFiles: assetCount,
    validImageRefsInJson: validUrls,
    brokenImageRefs: brokenUrls.length,
    unresolvedGamePaths: rawGamePaths.length
  });

  if (brokenUrls.length > 0) {
    console.log(`[${tab}] Broken URLs (sample):`, brokenUrls.slice(0, 5));
  }
  if (rawGamePaths.length > 0) {
    console.log(`[${tab}] Raw Game Paths (sample):`, rawGamePaths.slice(0, 5));
  }
});

console.table(results);
