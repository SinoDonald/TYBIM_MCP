// Copyright © 2026 拓源數位科技. All rights reserved. See private/LICENSE.md.
// 個人自行開發功能，非 Study／上游公開程式；未經書面授權不得使用、複製、修改或散布。
import { z } from 'zod';
import type { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js';
import type { RevitBridge } from '../bridge.js';
import { loadWallEvidence } from './wall-evidence.js';
const elementId = z.string().regex(/^[1-9][0-9]{0,18}$/).refine(value => BigInt(value) <= 9223372036854775807n, 'Element ID exceeds Int64');
const documentId = z.string().min(1).describe('Exact documentId from revit_project_info');
const importIds = z.array(elementId).max(100).optional().describe('Linked DWG ImportInstance IDs; omitted means all links in the active view');
const layers = z.array(z.string().trim().min(1)).min(1).max(50).refine(names => new Set(names).size === names.length, 'Duplicate layers');
const operationId = z.string().regex(/^[a-f0-9]{32}$/);
export function registerPrivateTools(server: McpServer, bridge: RevitBridge): void {
  const call = async (method: string, args: Record<string, unknown>, timeout = 60000) => {
    try {
      const data: any = await bridge.call(method, args, timeout);
      const evidence = await loadWallEvidence(data?.result?.response ?? data?.response);
      const content = [{ type: 'text' as const, text: JSON.stringify(data) }, ...evidence.images,
        ...evidence.errors.map(text => ({ type: 'text' as const, text: '截圖讀取訊息：' + text }))];
      return { isError: ['failed', 'rolledBack'].includes(data?.status), content };
    } catch (error) { return { isError: true, content: [{ type: 'text' as const, text: error instanceof Error ? error.message : String(error) }] }; }
  };
  server.registerTool('revit_private_tutorial_view_info', {
    description:'拓源數位科技 教學工具：讀取目前 Revit 專案名稱、視圖名稱、視圖種類與視圖 ID。' + '先呼叫 revit_project_info 取得目前 documentId。不修改模型。',
    inputSchema: {documentId},
    annotations: {readOnlyHint: true, destructiveHint: false, idempotentHint: true, openWorldHint: false }
  }, args => call('upstream.private.tutorial_view_info', args));
  server.registerTool('revit_private_get_cad_layers', {
    description: '拓源數位科技 自有開發：自動建柱、樑、板、牆前，讀取目前視圖連結 CAD 圖層、牆雙線比例／建議圖層、柱輪廓數、樑圖層名稱特徵、基本牆與樓板類型、預設上下樓層。使用者要求依 CAD 自動建牆且未指定圖層時，若 recommendedLayers 有結果，直接省略 layers，交由 Revit 採用推薦牆層與開口層；不要另列圖層組合提問，也不要只因其他層雙線比例高就自行加入。若沒有推薦結果、或使用者明確要自選，才詢問圖層。寫入時照常顯示操作參數供確認。 No model changes. Units mm. ',
    inputSchema: { documentId, importIds },
    annotations: { readOnlyHint: true, destructiveHint: false, idempotentHint: true, openWorldHint: false }
  }, args => call('upstream.private.get_cad_layers', args));
  server.registerTool('revit_private_create_walls_from_cad', {
    description: '拓源數位科技 自有開發：自動建牆，預設只建立牆，不同步建柱、樑、板、門或窗。CAD 開口圖層可銜接牆線，並不代表使用者要求放門窗。只有明確要求門時 placeDoors=true；明確要求窗時 placeWindows=true；只要求門不得順便建窗，反之亦然。柱與板應使用獨立工具，除非使用者明確要求組合建立。先查詢專案與 CAD 圖層並確認上下樓層。使用者要求依 CAD 自動建牆且未指定圖層時，若 recommendedLayers 有結果，直接省略 layers，交由 Revit 採用推薦牆層與開口層；不要另列圖層組合提問，也不要只因其他層雙線比例高就自行加入。若沒有推薦結果、或使用者明確要自選，才詢問圖層。寫入時照常顯示操作參數供確認。使用者未指定牆型時，省略 wallTypeId／wallTypeName，依 CAD 厚度自動選型，缺少同厚度類型時可複製單層牆型；不得自行固定為 RC 牆 15cm。建牆先停用兩端接合並提交牆體，再預設 autoJoin=true 逐組先嘗試牆端、失敗再嘗試幾何接合；兩種都失敗只復原該組接合，牆體保留。使用者要求只建不接合時 autoJoin=false。建立回傳成功不表示全部接合成功，請查看 autoJoin 的 joinedPairs／failedPairs。結果列出 wallIds，失敗包含座標／診斷截圖（若可取得），請檢查。Units mm. Modifies model and requires parameter confirmation; no geometric trial preview. Keep the same operationId and query revit_upstream_operation_status after timeout; never blindly retry. ',
    inputSchema: { documentId, operationId, importIds,
      layers: layers.optional().describe('自動建模時省略，由 Revit 選牆線與開口層。僅使用者明確指定圖層時填寫'),
      wallTypeId: elementId.optional(), wallTypeName: z.string().min(1).optional(),
      baseLevel: z.string().min(1).optional().describe('省略時取目前平面視圖樓層'), topLevel: z.string().min(1).optional().describe('省略時取基準樓層的上一層'), byLevel: z.boolean().default(false),
      placeColumns: z.boolean().default(false), columnLayers: layers.optional(),
      placeFloors: z.boolean().default(false), floorTypeName: z.string().min(1).optional(),
      placeDoors: z.boolean().default(false).describe('使用者明確要求才嘗試放門，不會自動放窗'),
      placeWindows: z.boolean().default(false).describe('使用者明確要求才嘗試放窗，不會自動放門'),
      placeOpenings: z.boolean().default(false).describe('舊版相容參數，true 代表門窗兩者；只要求門或窗時保持 false，改用個別開關'), windowSillHeight: z.number().min(0).max(10000).optional(),
      autoJoin: z.boolean().default(true).describe('先提交牆體再自動逐組接合；失敗保留牆。使用者要求不接合時設 false'),
      maxThickness: z.number().positive().max(10000).default(1500) },
    annotations: { readOnlyHint: false, destructiveHint: true, idempotentHint: true, openWorldHint: false }
  }, args => call('upstream.private.create_walls_from_cad', args, 180000));
  const write = { readOnlyHint: false, destructiveHint: true, idempotentHint: true, openWorldHint: false };
  const guard = ' Modifies model; requires parameter confirmation, not geometric preview. Use the exact documentId and unique operationId; after timeout query revit_upstream_operation_status with the SAME IDs, never blindly retry. ';
  server.registerTool('revit_private_join_walls', {
    description: '拓源數位科技 自有開發【牆接合】：只處理明確指定的基本牆 ID，批次提交，失敗時二分隔離問題組；失敗僅復原該組，保留原牆與先前成功的接合。mode=auto 預設先嘗試牆端、失敗再嘗試幾何接合；mode=geometry 處理幾何干涉，牆端保持原設定；mode=wallEnds 恢復候選牆端接合，需先確認。不得把整個模型作為預設範圍。失敗結果包含有效牆 ID、mm 問題座標、失敗識別碼、PNG 截圖與報告路徑（截圖若無法輸出會明確說明）。部分失敗時 status=failed 但成功接合可能已保留，必須看 joinedPairs／failedPairs，不得盲目重試。'+guard,
    inputSchema: {documentId,operationId,
      wallIds:z.array(elementId).min(2).max(500).refine(ids=>new Set(ids).size===ids.length,'Duplicate wall IDs'),
      mode:z.enum(['auto','geometry','wallEnds']).default('auto'),toleranceMm:z.number().min(0).max(50).default(5),
      maxPairs:z.number().int().min(1).max(2000).default(1000),captureLimit:z.number().int().min(0).max(5).default(3)},annotations:write
  },args=>call('upstream.private.join_walls',args,180000));
  server.registerTool('revit_private_auto_join', {
    description:'拓源數位科技 自有開發【自動接合／取消接合】：柱（含結構柱）、樑、牆、板。elementIds 明確指定 2～500 個元素，或省略 IDs、明確指定目前視圖的 hostCategory 主體與 targetCategories 目標品類，兩種範圍不可混用，不預設整個模型。依包圍盒找候選組，逐組獨立交易；失敗只回復該組，保留元素及先前成功操作。action=unjoin 僅取消幾何接合，不停用牆端接合；牆端請用 join_walls。接合預設由其他元件切割樓板，可指定 preserve 保留順序或 floorCuts 由板切割。提供元素 ID、問題位置、診斷截圖與報告；部分失敗 status=failed 時須查看 completedPairs，不得重做整批。'+guard,
    inputSchema:{documentId,operationId,
      elementIds:z.array(elementId).min(2).max(500).refine(ids=>new Set(ids).size===ids.length,'Duplicate element IDs').optional(),
      hostCategory:z.enum(['columns','beams','walls','floors']).optional(),
      targetCategories:z.array(z.enum(['columns','beams','walls','floors'])).min(1).max(4).refine(ids=>new Set(ids).size===ids.length,'Duplicate categories').optional(),
      action:z.enum(['join','unjoin']).default('join'),floorPriority:z.enum(['preserve','floorCuts','otherCutsFloor']).optional(),
      toleranceMm:z.number().min(0).max(50).default(5),maxPairs:z.number().int().min(1).max(2000).default(1000),captureLimit:z.number().int().min(0).max(5).default(3)},annotations:write
  },args=>{
    if(args.elementIds ? args.hostCategory!==undefined || args.targetCategories!==undefined : !args.hostCategory || !args.targetCategories)
      return {isError:true,content:[{type:'text' as const,text:'請指定 elementIds，或指定 hostCategory＋targetCategories，兩種範圍不可混用。'}]};
    return call('upstream.private.auto_join',args,180000);
  });
  server.registerTool('revit_private_create_beams_from_cad', {
    description: '拓源數位科技 自有開發【自動建樑／梁】：讀取目前視圖裁剪範圍內連結 DWG 的平行雙線建立結構樑；中心線圖可指定 pairEdges=false 並提供 beamTypeId，樑頂齊指定樓層；RC 標註 B23(50X70) 為 cm，鋼樑 H500X200 為 mm。讀不到文字時梁深採寬度乘 defaultDepthRatio 並回報，鋼樑沒有相符族型則略過。placeColumns=true 時一併建立下一層至樑樓層的柱。可從設定的 Revit 族庫載入混凝土族群及複製尺寸類型，先查 get_cad_layers。'+guard,
    inputSchema: {documentId,operationId,importIds,layers:layers.optional(),level:z.string().min(1).optional(),pairEdges:z.boolean().default(true),beamTypeId:elementId.optional().describe("單線建樑時必填，使用指定結構構架類型"),minWidthMm:z.number().positive().default(150),maxWidthMm:z.number().positive().max(10000).default(1200),defaultDepthRatio:z.number().min(.5).max(5).default(1.4),placeColumns:z.boolean().default(false),columnLayers:layers.optional()},annotations:write
  },args=>call('upstream.private.create_beams_from_cad',args,180000));
  server.registerTool('revit_private_create_columns_from_cad', {
    description:'拓源數位科技 自有開發【自動建柱】：依 CAD 矩形／圓形柱輪廓放置柱，不建樑或牆。先查 get_cad_layers 的 columnTypes 或 get_column_types，讓使用者選擇柱型並傳 columnTypeId。指定時使用所選結構柱或建築柱 Type 的原尺寸；省略時依 CAD 尺寸自動選用結構柱，必要時載入族群及複製尺寸類型。不得只因名稱或尺寸參數不符就宣稱沒有柱型。裁剪至目前視圖範圍；layers 省略時判定柱圖層。柱底與柱頂可指定，省略使用目前平面樓層及其上一層。'+guard,
    inputSchema:{documentId,operationId,importIds,columnTypeId:elementId.optional().describe('使用者選定的柱 Type ID，保持原 Type 尺寸'),layers:layers.optional().describe("舊版柱圖層別名；優先使用 columnLayers"),columnLayers:layers.optional(),baseLevel:z.string().min(1).optional(),topLevel:z.string().min(1).optional()},annotations:write
  },args=>call('upstream.private.create_columns_from_cad',args,180000));
  server.registerTool('revit_private_create_floors_from_cad', {
    description:'拓源數位科技 自有開發【自動建板／樓板】：依指定樓層的樑、基本牆及柱截面圍合區域建立結構樓板，檢查既有樓板實體重疊。CAD 輔助排除井道與樓梯，依視圖裁剪範圍建板。'+guard,
    inputSchema:{documentId,operationId,importIds,level:z.string().min(1).optional(),floorTypeName:z.string().min(1).optional()},annotations:write
  },args=>call('upstream.private.create_floors_from_cad',args,180000));
}
