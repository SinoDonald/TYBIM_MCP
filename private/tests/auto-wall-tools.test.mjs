// Copyright © 2026 拓源數位科技. All rights reserved. See private/LICENSE.md.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { registerPrivateTools } from '../../server/build/private/register.js';
import { McpGateway } from '../../server/build/chat/gateway.js';
import { ApiTools } from '../../server/build/chat/api-tools.js';
import { instructions } from '../../server/build/chat/types.js';
const { z } = createRequire(new URL('../../server/package.json', import.meta.url))('zod');
const definitions = new Map();
const calls = [];
let reply = { status: 'completed' };
registerPrivateTools({ registerTool: (name, options, action) => definitions.set(name, { options, action }) }, {
  call: async (method, args, timeout) => { calls.push({ method, args, timeout }); return reply; }
});
const create = definitions.get('revit_private_create_walls_from_cad');
const parameters = { documentId: 'doc', operationId: 'a'.repeat(32), layers: ['A_WALL'], wallTypeId: '123', baseLevel: 'FL1', topLevel: 'FL2' };
test('personal tool names and annotations stay separate from Study/upstream', () => {
  assert.deepEqual([...definitions.keys()].sort(), ['revit_private_tutorial_view_info','revit_private_get_cad_layers','revit_private_create_walls_from_cad','revit_private_join_walls','revit_private_auto_join','revit_private_create_beams_from_cad','revit_private_create_columns_from_cad','revit_private_create_floors_from_cad'].sort());
  assert.equal(create.options.annotations.readOnlyHint, false);
  assert.equal(definitions.get('revit_private_get_cad_layers').options.annotations.readOnlyHint, true);
});
test('CAD schema rejects duplicate layers and IDs outside Revit Int64', () => {
  const schema = z.object(create.options.inputSchema);
  assert.equal(schema.safeParse({...parameters,layers:['A_WALL','A_WALL']}).success,false);
  assert.equal(schema.safeParse({...parameters,wallTypeId:'9223372036854775808'}).success,false);
  assert.equal(schema.safeParse({...parameters,operationId:'retry'}).success,false);
  assert.equal(schema.parse(parameters).maxThickness,1500);
  assert.equal(schema.parse(parameters).placeColumns,false);
  assert.equal(schema.parse(parameters).placeFloors,false);
  assert.equal(schema.parse(parameters).placeOpenings,false);
  assert.equal(schema.parse(parameters).placeDoors,false);
  assert.equal(schema.parse(parameters).placeWindows,false);
});
test('native private bridge receives precise operation and long deadline; rollback is an error', async () => {
  calls.length=0; reply={status:'rolledBack'};
  assert.equal((await create.action(parameters)).isError,true);
  assert.equal(calls[0].method,'upstream.private.create_walls_from_cad');
  assert.equal(calls[0].timeout,180000);
  assert.deepEqual(calls[0].args,parameters);
});
for(const name of [...definitions.keys()].filter(name=>name.includes('_create_'))) test(`${name} cannot bypass project-bound confirmation`, async () => {
  const events=[];let approved=false;let confirmation;
  const client={callTool:async(request,_schema,options)=>{
    events.push(request.name);
    if(request.name==='revit_project_info')return{content:[{type:'text',text:JSON.stringify({documentId:'doc',title:'CAD test'})}]};
    assert.equal(options.timeout,185000);return{content:[{type:'text',text:'{"status":"completed"}'}]};
  },close:async()=>{}};
  const gateway=new McpGateway(()=>{},async request=>{confirmation=request;return approved;},client);
  gateway.tools=[{name,annotations:{readOnlyHint:false}}];
  assert.equal((await gateway.call(name,parameters,new AbortController().signal)).isError,true);
  assert.deepEqual(events,['revit_project_info']);
  approved=true;
  await gateway.call(name,parameters,new AbortController().signal);
  assert.deepEqual(confirmation.preview.arguments,parameters);
  assert.equal(confirmation.preview.title,'CAD test');
  assert.equal(events.at(-1),name);
});
test('API tool search discovers personal CAD wall tools',()=>{
  const tools=[...definitions].map(([name,item])=>({name,description:item.options.description,inputSchema:{type:'object'}}));
  const selected=new ApiTools(tools).load('CAD 自動建牆 圖層');
  assert.ok(selected.some(t=>t.name==='revit_private_create_walls_from_cad'));
});

test('beam defaults and bounds are explicit before confirmation',()=>{
 const schema=z.object(definitions.get('revit_private_create_beams_from_cad').options.inputSchema);
 const input={documentId:'doc',operationId:'a'.repeat(32)};
 assert.equal(schema.parse(input).placeColumns,false);
 assert.equal(schema.parse(input).defaultDepthRatio,1.4);
 assert.equal(schema.safeParse({...input,defaultDepthRatio:100}).success,false);
 assert.equal(schema.safeParse({...input,layers:['COL','COL']}).success,false);
});
test('all personal CAD writes use native long deadline and report failed results',async()=>{
 for(const [name,item] of definitions){if(!name.includes('_create_'))continue;
  calls.length=0;reply={status:'failed'};assert.equal((await item.action(parameters)).isError,true);
  assert.equal(calls[0].timeout,180000);assert.equal(calls[0].method,'upstream.private.'+name.slice('revit_private_'.length));
 }
});
test('column and slab requests are discoverable by Chinese synonyms',()=>{
 const tools=[...definitions].map(([name,item])=>({name,description:item.options.description,inputSchema:{type:'object'}}));
 for(const [query,name] of [['自動建柱','revit_private_create_columns_from_cad'],['自動建樑','revit_private_create_beams_from_cad'],['自動建板','revit_private_create_floors_from_cad']]){
  assert.ok(new ApiTools(tools).load(query).some(tool=>tool.name===name));
 }
});
test('proprietary notices never turn into a product authorization prerequisite',()=>{
 for(const [,item] of definitions)assert.doesNotMatch(item.options.description,/written permission|authorization required|書面授權|取得授權/i);
 assert.match(instructions,/操作時不要詢問產品授權/);
 assert.match(instructions,/模型修改仍使用既有參數確認/);
});
