// Copyright © 2026 拓源數位科技. All rights reserved. See private/LICENSE.md.
import { readFile, realpath, stat } from 'node:fs/promises';
import { extname, isAbsolute, join, relative, resolve } from 'node:path';

export async function loadWallEvidence(report: any, root = join(process.env.LOCALAPPDATA ?? '', 'TYBIM', 'McpDiagnostics')) {
  const images: Array<{ type: 'image'; data: string; mimeType: string }> = [];
  const errors: string[] = [];
  const paths = report?.screenshotPaths;
  if (!Array.isArray(paths) || paths.length === 0) return { images, errors };
  // Read only generated diagnostics, never arbitrary paths returned in tool text.
  let realRoot: string;
  try { realRoot = await realpath(resolve(root)); } catch { return { images, errors: ['找不到診斷截圖目錄。'] }; }
  for (const item of paths.slice(0, 5)) {
    try {
      if (typeof item !== 'string') throw new Error('截圖路徑無效');
      const path = await realpath(item), rel = relative(realRoot, path);
      if (!rel || rel === '..' || rel.startsWith('..\\') || rel.startsWith('../') || isAbsolute(rel) || extname(path).toLowerCase() !== '.png')
        throw new Error('拒絕讀取診斷目錄以外的圖片');
      const info = await stat(path);
      if (!info.isFile() || info.size > 4 * 1024 * 1024) throw new Error('截圖過大或不是檔案');
      const data = await readFile(path);
      if (!data.subarray(0, 8).equals(Buffer.from([137,80,78,71,13,10,26,10]))) throw new Error('不是 PNG 截圖');
      images.push({ type: 'image', data: data.toString('base64'), mimeType: 'image/png' });
    } catch (error) { errors.push(error instanceof Error ? error.message : String(error)); }
  }
  return { images, errors };
}
