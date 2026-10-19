const fs = require('fs');
const path = require('path');

const projectRoot = path.resolve('C:/2026/tof/tof-datamine-site');

// 1. Upgrade image-copier.js
const imageCopierContent = `/**
 * image-copier.js
 *
 * Shared utility for processors to copy exported PNGs from raw_exports into
 * datamine/<tab>/assets/... and dist_datamine_bundle/datamine/<tab>/assets/...
 * and rewrite game paths to local relative URLs.
 */
const fs = require('fs');
const path = require('path');

class ImageCopier {
  constructor(rawDir, projectRoot) {
    this.rawDir = rawDir;
    this.projectRoot = projectRoot;
    this.pngIndex = new Map(); // lowercase leaf name (no ext) -> full path
    this.relPathIndex = new Map(); // normalized relative game path -> full path
    this.stats = {}; // tab -> count
    this.missingAssets = [];
    this.init();
  }

  init() {
    const searchDirs = [
      this.rawDir,
      path.join(this.projectRoot, 'tof-fast-datamine', 'raw_exports'),
      path.join(this.projectRoot, 'raw_exports'),
      path.join(this.projectRoot, '..', 'temperary'),
      path.join(this.projectRoot, 'temperary')
    ].filter((d, i, arr) => d && fs.existsSync(d) && arr.indexOf(d) === i);

    const walk = (dir, depth = 0) => {
      if (depth > 20) return;
      try {
        const entries = fs.readdirSync(dir, { withFileTypes: true });
        for (const e of entries) {
          const full = path.join(dir, e.name);
          if (e.isFile() && e.name.toLowerCase().endsWith('.png')) {
            const leafNoExt = path.basename(e.name, path.extname(e.name)).toLowerCase();
            if (!this.pngIndex.has(leafNoExt)) {
              this.pngIndex.set(leafNoExt, full);
            }
            const rel = path.relative(dir, full).replace(/\\\\/g, '/').toLowerCase();
            this.relPathIndex.set(rel, full);
          } else if (e.isDirectory()) {
            walk(full, depth + 1);
          }
        }
      } catch {}
    };

    for (const d of searchDirs) {
      walk(d);
    }
  }

  /**
   * Resolves a game asset reference to a source PNG file on disk.
   */
  resolveSourcePng(assetRef) {
    if (!assetRef) return null;
    const refStr = typeof assetRef === 'object' ? (assetRef.AssetPathName || assetRef.asset_path_name || '') : String(assetRef);
    if (!refStr || refStr === 'None' || refStr === 'null') return null;

    let clean = refStr.trim().replace(/\\\\/g, '/');
    const dotIdx = clean.lastIndexOf('.');
    if (dotIdx > 0 && !clean.endsWith('.png')) {
      clean = clean.substring(0, dotIdx);
    }

    const leafNoExt = path.basename(clean, '.png').toLowerCase();

    // Check direct relative path variations
    let relGame = clean;
    if (relGame.startsWith('/Game/')) relGame = relGame.substring(6);
    else if (relGame.startsWith('Game/')) relGame = relGame.substring(5);
    else if (relGame.startsWith('/')) relGame = relGame.substring(1);

    const relCandidates = [
      \`hotta/content/\${relGame.toLowerCase()}.png\`,
      \`content/\${relGame.toLowerCase()}.png\`,
      \`\${relGame.toLowerCase()}.png\`,
      \`hotta/\${relGame.toLowerCase()}.png\`,
      \`resources/\${relGame.toLowerCase()}.png\`
    ];

    for (const cand of relCandidates) {
      if (this.relPathIndex.has(cand)) {
        return this.relPathIndex.get(cand);
      }
    }

    // Direct filesystem check
    for (const cand of relCandidates) {
      const full = path.join(this.rawDir, cand);
      if (fs.existsSync(full)) return full;
    }

    // Fallback 1: Direct leaf match
    if (this.pngIndex.has(leafNoExt)) {
      return this.pngIndex.get(leafNoExt);
    }

    // Fallback 2: Check variations by stripping common prefixes
    const prefixes = ['tx_', 'item_', 'icon_', 'ui_', 'tips_avatar_', 'skillmodule_', 'fashion_icon_', 'avatar_'];
    for (const pfx of prefixes) {
      if (leafNoExt.startsWith(pfx)) {
        const stripped = leafNoExt.substring(pfx.length);
        if (this.pngIndex.has(stripped)) {
          return this.pngIndex.get(stripped);
        }
      }
    }

    // Fallback 3: Check if adding common prefixes matches
    for (const pfx of prefixes) {
      const prefixed = pfx + leafNoExt;
      if (this.pngIndex.has(prefixed)) {
        return this.pngIndex.get(prefixed);
      }
    }

    return null;
  }

  /**
   * Copies the resolved PNG into datamine/<tab>/assets/<subdir>/<filename>.png
   * and (if present) into tof-fast-datamine/dist_datamine_bundle/datamine/<tab>/assets/<subdir>/<filename>.png.
   * Returns the relative URL (e.g. 'assets/icons/foo.png').
   */
  copyAsset(tab, assetRef, destSubdir = '') {
    if (!assetRef) return null;
    const srcFile = this.resolveSourcePng(assetRef);
    if (!srcFile) {
      const refStr = typeof assetRef === 'object' ? (assetRef.AssetPathName || '') : String(assetRef);
      if (refStr && refStr !== 'None' && refStr !== 'null') {
        this.missingAssets.push({ tab, assetRef: refStr });
      }
      return null;
    }

    const filename = path.basename(srcFile);
    const destDirs = [
      destSubdir
        ? path.join(this.projectRoot, 'datamine', tab, 'assets', destSubdir)
        : path.join(this.projectRoot, 'datamine', tab, 'assets'),
      destSubdir
        ? path.join(this.projectRoot, 'tof-fast-datamine', 'dist_datamine_bundle', 'datamine', tab, 'assets', destSubdir)
        : path.join(this.projectRoot, 'tof-fast-datamine', 'dist_datamine_bundle', 'datamine', tab, 'assets')
    ];

    for (const destDir of destDirs) {
      const parent = path.dirname(destDir);
      if (!fs.existsSync(parent) && !destDir.includes('dist_datamine_bundle')) {
        continue;
      }
      if (!fs.existsSync(destDir)) {
        fs.mkdirSync(destDir, { recursive: true });
      }

      const destFile = path.join(destDir, filename);
      if (!fs.existsSync(destFile)) {
        fs.copyFileSync(srcFile, destFile);
      }

      // Also copy / create .thumb.png
      const thumbName = filename.replace(/\\.png$/i, '.thumb.png');
      const destThumb = path.join(destDir, thumbName);
      if (!fs.existsSync(destThumb)) {
        fs.copyFileSync(srcFile, destThumb);
      }
    }

    this.stats[tab] = (this.stats[tab] || 0) + 1;

    const relUrl = destSubdir ? \`assets/\${destSubdir}/\${filename}\` : \`assets/\${filename}\`;
    return relUrl;
  }

  getStats() {
    return this.stats;
  }
}

module.exports = ImageCopier;
`;

fs.writeFileSync(path.join(projectRoot, 'pipeline', 'processors', 'image-copier.js'), imageCopierContent, 'utf8');
console.log('Successfully wrote image-copier.js');
