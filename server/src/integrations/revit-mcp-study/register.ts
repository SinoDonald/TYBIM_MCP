import { runBatchedFrames, type WalkthroughFrameBatchArgs } from './walkthrough-batch.js';
import { createHash } from 'node:crypto';
import type { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js';
import { AjvJsonSchemaValidator } from '@modelcontextprotocol/sdk/validation/ajv';
import { z } from 'zod';
import catalog from './catalog.json' with { type: 'json' };
import type { RevitBridge } from '../../bridge.js';

// Zod supplies discoverable parameter types; the pinned complete upstream JSON
// schema is ALSO validated by AJV so constraints not represented here are kept.
function toZod(s: any): z.ZodTypeAny {
  let type: z.ZodTypeAny;
  if (s.enum?.length) type = z.union(s.enum.map((v: any) => z.literal(v)) as any);
  else if (s.const !== undefined) type = z.literal(s.const);
  else if (s.anyOf || s.oneOf) type = z.union((s.anyOf || s.oneOf).map(toZod) as any);
  else if (Array.isArray(s.type)) type = z.union(s.type.map((t: string) => toZod({ ...s, type: t })) as any);
  else switch (s.type) {
    case 'string': {
      let value = z.string();
      if (s.minLength !== undefined) value = value.min(s.minLength);
      if (s.maxLength !== undefined) value = value.max(s.maxLength);
      if (s.pattern) value = value.regex(new RegExp(s.pattern));
      type = value; break;
    }
    case 'number': case 'integer': {
      let value = s.type === 'integer' ? z.number().int() : z.number();
      if (s.minimum !== undefined) value = value.min(s.minimum);
      if (s.maximum !== undefined) value = value.max(s.maximum);
      type = value; break;
    }
    case 'boolean': type = z.boolean(); break;
    case 'null': type = z.null(); break;
    case 'array': {
      let value = z.array(toZod(s.items || {}));
      if (s.minItems !== undefined) value = value.min(s.minItems);
      if (s.maxItems !== undefined) value = value.max(s.maxItems);
      type = value; break;
    }
    case 'object': type = z.object(shape(s)).passthrough(); break;
    default: type = z.any();
  }
  if (s.description) type = type.describe(s.description);
  if (s.default !== undefined) type = type.default(s.default);
  return type;
}
function shape(schema: any): z.ZodRawShape {
  return Object.fromEntries(Object.entries(schema.properties || {}).map(([key, value]) => {
    const type = toZod(value);
    return [key, schema.required?.includes(key) ? type : type.optional()];
  }));
}
function failed(value: any): boolean { return !!value && (value.status === 'rolledBack' || value.status === 'failed' || value.Success === false || value.success === false); }
// Keep local column fixes when the pinned upstream catalog is regenerated.
function columnTool(tool: any): any {
  if (tool.name === 'get_column_types') return { ...tool,
    description: tool.description + ' 同時查詢結構柱與建築柱。篩選無符合時查看 availableColumnTypes，請讓使用者選擇並以 elementId 作為 columnTypeId。' };
  if (tool.name !== 'create_column' && tool.name !== 'create_columns_from_dwg') return tool;
  return { ...tool,
    description: tool.description + ' 先用 get_column_types 列出已載入柱型，讓使用者選擇 columnTypeId。名稱或材質條件無符合不代表沒有柱型。指定 ID 時以該 Type 判斷結構柱或建築柱，保持原 Type 尺寸。'
      + (tool.name === 'create_columns_from_dwg' ? ' columnTypeId 與 familyName、textLayerName 不可同時指定。' : ''),
    inputSchema: { ...tool.inputSchema, properties: { ...tool.inputSchema.properties,
      columnTypeId: { type: 'integer', minimum: 1, description: 'get_column_types 回傳的 elementId，精確使用所選柱 Type 及其原尺寸' } } } };
}
export function registerStudyTools(server: McpServer, bridge: RevitBridge): void {
  const validator = new AjvJsonSchemaValidator();
  const slow = new Set(['read_source_file_sheets', 'copy_sheets_from_file', 'sync_sheet_parameters_from_source', 'inject_green_material_into_family',
    'open_document', 'save_document', 'reload_links', 'capture_view_image', 'run_camera_keyplan', 'list_cameras', 'run_camera_overview', 'create_camera_sheet']);
  const experimental = process.env.REVIT_MCP_EXPERIMENTAL === '1';
  for (const entry of catalog.filter(entry => entry.implemented && (experimental || !('experimental' in entry && entry.experimental)))) {
    const tool = columnTool(entry.tool), writes = tool.annotations?.readOnlyHint !== true;
    const validate = validator.getValidator<Record<string, unknown>>(tool.inputSchema as any);
    server.registerTool('revit_study_' + tool.name, {
      title: tool.title, description: tool.description + '\n來源：REVIT_MCP_study。先取得 TYBIM documentId。'
        + (writes ? ' 執行前顯示完整參數確認；operationId 為新的 32 碼十六進位。逾時先用 revit_upstream_operation_status 查詢同一 ID。' : '')
        + (entry.externalEffects ? ' 此操作可能寫檔、切換文件或影響其他文件，不能用目前模型的 Undo 完整回復。' : ''),
      inputSchema: { ...shape(tool.inputSchema), documentId: z.string().min(1), ...(writes ? { operationId: z.string().regex(/^[a-f0-9]{32}$/) } : {}) },
      annotations: { ...tool.annotations, readOnlyHint: !writes, openWorldHint: entry.externalEffects }
    }, async args => {
      const { documentId, operationId, ...parameters } = args;
      const checked = validate(parameters);
      if (!checked.valid) return { content: [{ type: 'text', text: checked.errorMessage }], isError: true };
      try {
        const method = 'upstream.study.' + entry.command;
        if (entry.command === 'export_walkthrough_frames' && (parameters as Record<string, unknown>).exportAll !== false) {
          // Preserve native idempotency when a user retries an interrupted batch.
          let first = true;
          const result = await runBatchedFrames(async batch => {
            const id = first ? operationId : createHash('sha256').update(operationId + ':' + batch.startIndex).digest('hex').slice(0, 32);
            first = false;
            const response: any = await bridge.call(method, { ...batch, documentId, operationId: id }, 180000);
            if (response?.status !== 'completed') throw new Error(JSON.stringify(response));
            return response.result;
          }, checked.data as WalkthroughFrameBatchArgs);
          return { content: [{ type: 'text', text: JSON.stringify({ operationId, status: 'completed', result }) }] };
        }
        const data: any = await bridge.call(method, { ...checked.data, documentId, operationId },
          'experimental' in entry && entry.experimental ? 180000 : slow.has(entry.command) ? 120000 : 60000);
        const body = data?.result ?? data;
        if (typeof body?.ImageBase64 === 'string') {
          const { ImageBase64, ...metadata } = body;
          const summary = data?.status ? { ...data, result: metadata } : metadata;
          return { content: [{ type: 'text', text: JSON.stringify(summary) }, { type: 'image', data: ImageBase64, mimeType: body.MimeType || 'image/png' }], isError: failed(data) };
        }
        return { content: [{ type: 'text', text: JSON.stringify(data) }], isError: failed(data) };
      } catch (error) { return { content: [{ type: 'text', text: JSON.stringify({ success: false, error: error instanceof Error ? error.message : String(error) }) }], isError: true }; }
    });
  }
}
