const fs = require('fs');
const path = require('path');

const projectRoot = path.resolve('C:/2026/tof/tof-datamine-site');
const testPath = path.join(projectRoot, 'tests', 'new-tab-assets.test.js');

const content = `const fs = require('fs');
const path = require('path');
const { describe, it } = require('node:test');
const assert = require('node:assert/strict');

describe('New-Tab Image Assets Audit', () => {
  const root = path.resolve(__dirname, '..');

  it('verifies matrices dataset has valid local assets and non-empty assets dir', () => {
    const assetsDir = path.join(root, 'datamine', 'matrices', 'assets');
    assert.ok(fs.existsSync(assetsDir), 'datamine/matrices/assets must exist');
    const files = fs.readdirSync(assetsDir);
    assert.ok(files.length > 20, \`matrices assets must contain icons, found \${files.length}\`);

    const dataFile = path.join(root, 'datamine', 'matrices', 'data', 'matrices.json');
    assert.ok(fs.existsSync(dataFile), 'matrices.json must exist');
    const data = JSON.parse(fs.readFileSync(dataFile, 'utf8'));
    const items = data.items || [];
    assert.ok(items.length > 0, 'matrices items must not be empty');

    let validIconCount = 0;
    for (const item of items) {
      if (item.icon && item.icon.startsWith('assets/')) {
        const full = path.join(root, 'datamine', 'matrices', item.icon);
        assert.ok(fs.existsSync(full), \`Referenced icon must exist on disk: \${full}\`);
        validIconCount++;
      }
    }
    assert.ok(validIconCount > 10, \`At least 10 matrices must have resolved local assets, found \${validIconCount}\`);
  });

  it('verifies relics dataset has valid local assets and non-empty assets dir', () => {
    const assetsDir = path.join(root, 'datamine', 'relics', 'assets');
    assert.ok(fs.existsSync(assetsDir), 'datamine/relics/assets must exist');
    const files = fs.readdirSync(assetsDir);
    assert.ok(files.length > 10, \`relics assets must contain icons, found \${files.length}\`);

    const dataFile = path.join(root, 'datamine', 'relics', 'data', 'relics.json');
    assert.ok(fs.existsSync(dataFile), 'relics.json must exist');
    const data = JSON.parse(fs.readFileSync(dataFile, 'utf8'));
    const items = data.items || [];
    assert.ok(items.length > 0, 'relics items must not be empty');

    let validCardCount = 0;
    for (const item of items) {
      if (item.card_image && item.card_image.startsWith('assets/')) {
        const full = path.join(root, 'datamine', 'relics', item.card_image);
        assert.ok(fs.existsSync(full), \`Referenced card_image must exist: \${full}\`);
        validCardCount++;
      }
    }
    assert.ok(validCardCount > 5, \`At least 5 relics must have resolved local assets, found \${validCardCount}\`);
  });

  it('verifies pets dataset has valid local assets and non-empty assets dir', () => {
    const assetsDir = path.join(root, 'datamine', 'pets', 'assets');
    assert.ok(fs.existsSync(assetsDir), 'datamine/pets/assets must exist');
    const files = fs.readdirSync(assetsDir);
    assert.ok(files.length > 10, \`pets assets must contain icons, found \${files.length}\`);

    const dataFile = path.join(root, 'datamine', 'pets', 'data', 'pets.json');
    assert.ok(fs.existsSync(dataFile), 'pets.json must exist');
    const data = JSON.parse(fs.readFileSync(dataFile, 'utf8'));
    const items = data.items || [];

    let validPetCount = 0;
    for (const item of items) {
      if (item.icon && item.icon.startsWith('assets/')) {
        const full = path.join(root, 'datamine', 'pets', item.icon);
        assert.ok(fs.existsSync(full), \`Referenced pet icon must exist: \${full}\`);
        validPetCount++;
      }
    }
    assert.ok(validPetCount > 5, \`At least 5 pets must have resolved local assets, found \${validPetCount}\`);
  });

  it('verifies outfits dataset has valid local assets and non-empty assets dir', () => {
    const assetsDir = path.join(root, 'datamine', 'outfits', 'assets');
    assert.ok(fs.existsSync(assetsDir), 'datamine/outfits/assets must exist');
    const files = fs.readdirSync(assetsDir);
    assert.ok(files.length > 10, \`outfits assets must contain icons, found \${files.length}\`);
  });

  it('verifies void-rift dataset has valid local assets and non-empty assets dir', () => {
    const assetsDir = path.join(root, 'datamine', 'void-rift', 'assets');
    assert.ok(fs.existsSync(assetsDir), 'datamine/void-rift/assets must exist');
    const files = fs.readdirSync(assetsDir);
    assert.ok(files.length > 10, \`void-rift assets must contain icons, found \${files.length}\`);

    const dataFile = path.join(root, 'datamine', 'void-rift', 'data', 'void-rift.json');
    assert.ok(fs.existsSync(dataFile), 'void-rift.json must exist');
    const data = JSON.parse(fs.readFileSync(dataFile, 'utf8'));
    const bosses = data.bosses || {};

    let validBossImgCount = 0;
    for (const b of Object.values(bosses)) {
      if (b.image && b.image.startsWith('assets/')) {
        const full = path.join(root, 'datamine', 'void-rift', b.image);
        assert.ok(fs.existsSync(full), \`Referenced void boss image must exist: \${full}\`);
        validBossImgCount++;
      }
    }
    assert.ok(validBossImgCount > 5, \`At least 5 void bosses must have resolved local assets, found \${validBossImgCount}\`);
  });

  it('verifies final-trial dataset has valid local assets and non-empty assets dir', () => {
    const assetsDir = path.join(root, 'datamine', 'final-trial', 'assets');
    assert.ok(fs.existsSync(assetsDir), 'datamine/final-trial/assets must exist');
    const files = fs.readdirSync(assetsDir);
    assert.ok(files.length > 10, \`final-trial assets must contain icons, found \${files.length}\`);
  });

  it('verifies bestiary dataset has valid local monster assets', () => {
    const assetsDir = path.join(root, 'datamine', 'bestiary', 'assets', 'monsters');
    assert.ok(fs.existsSync(assetsDir), 'datamine/bestiary/assets/monsters must exist');
    const files = fs.readdirSync(assetsDir);
    assert.ok(files.length > 100, \`bestiary must contain > 100 monster assets, found \${files.length}\`);
  });

  it('verifies other-content dataset has valid local assets and non-empty assets dir', () => {
    const assetsDir = path.join(root, 'datamine', 'other-content', 'assets');
    assert.ok(fs.existsSync(assetsDir), 'datamine/other-content/assets must exist');
    const files = fs.readdirSync(assetsDir);
    assert.ok(files.length > 10, \`other-content assets must contain icons, found \${files.length}\`);

    const raidsFile = path.join(root, 'datamine', 'other-content', 'data', 'raids.json');
    assert.ok(fs.existsSync(raidsFile), 'raids.json must exist');
    const raidsData = JSON.parse(fs.readFileSync(raidsFile, 'utf8'));
    let validRaidImgCount = 0;
    for (const r of (raidsData.raids || [])) {
      if (r.image && r.image.startsWith('assets/')) {
        const full = path.join(root, 'datamine', 'other-content', r.image);
        assert.ok(fs.existsSync(full), \`Referenced raid image must exist: \${full}\`);
        validRaidImgCount++;
      }
    }
    assert.ok(validRaidImgCount >= 10, \`At least 10 raids must have resolved local assets, found \${validRaidImgCount}\`);
  });

  it('verifies gear dataset has valid space support assets', () => {
    const assetsDir = path.join(root, 'datamine', 'gear', 'assets');
    assert.ok(fs.existsSync(assetsDir), 'datamine/gear/assets must exist');
    const files = fs.readdirSync(assetsDir);
    assert.ok(files.length > 10, \`gear assets must contain icons, found \${files.length}\`);
  });

  it('verifies bundle assets directories are populated for portable export', () => {
    const bundleDatamine = path.join(root, 'tof-fast-datamine', 'dist_datamine_bundle', 'datamine');
    const expectedTabs = ['bestiary', 'matrices', 'relics', 'outfits', 'pets', 'void-rift', 'final-trial', 'other-content', 'gear'];
    for (const tab of expectedTabs) {
      const tabAssets = path.join(bundleDatamine, tab, 'assets');
      assert.ok(fs.existsSync(tabAssets), \`dist_datamine_bundle/datamine/\${tab}/assets must exist\`);
    }
  });
});
`;

fs.writeFileSync(testPath, content, 'utf8');
console.log('Successfully updated new-tab-assets.test.js');
