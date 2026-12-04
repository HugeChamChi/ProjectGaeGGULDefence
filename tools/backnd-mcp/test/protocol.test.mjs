import test from 'node:test';
import assert from 'node:assert/strict';
import path from 'node:path';
import fs from 'node:fs';
import { createRequire } from 'node:module';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js';
import { projectRoot } from '../balance.mjs';

test('real stdio client lists tools and validates/exports/verifies/compares with error propagation', async t => {
  const client = new Client({name:'ggd-backnd-test',version:'1.0.0'});
  const transport = new StdioClientTransport({command:process.execPath,args:[path.join(projectRoot,'tools/backnd-mcp/server.mjs')],stderr:'pipe'});
  await client.connect(transport);
  t.after(() => client.close());
  const list = await client.listTools();
  for (const name of ['backnd_function_setup', 'configure_google_purchase_function', 'list_backnd_functions',
    'build_google_purchase_function', 'deploy_google_purchase_function', 'db_account_rows', 'delete_db_account_rows'])
    assert.ok(list.tools.some(tool => tool.name === name), `missing ${name}`);
  // 삭제 도구는 계정 행 삭제 하나뿐이고 destructive로 표시한다.
  assert.ok(!list.tools.some(tool => /delete|create_table/.test(tool.name) && tool.name !== 'delete_db_account_rows'));
  assert.equal(list.tools.find(tool => tool.name === 'delete_db_account_rows').annotations.destructiveHint, true);
  const fixtures = path.join(projectRoot,'outputs/backnd-mcp');
  fs.mkdirSync(fixtures,{recursive:true});
  const id = 'test-' + Date.now();
  const input = path.join(fixtures,id+'.json');
  const workbook = createRequire(import.meta.url)('../../planner-studio/app/content-workbook.cjs');
  fs.writeFileSync(input,JSON.stringify(workbook.engine().Studio.create()));
  t.after(() => { fs.rmSync(input,{force:true}); fs.rmSync(path.join(fixtures,id),{recursive:true,force:true}); });
  const call = (name,args) => client.callTool({name,arguments:args});
  const invalidDeployment = await call('deploy_google_purchase_function', { environment: 'PROD' });
  assert.equal(invalidDeployment.isError, true);
  const research = await call('validate_research_balance',{sourceFile:'Assets/WorkSpace/USW/Resources/ResearchBalance.json'});
  assert.ok(!research.isError,research.content[0].text);
  assert.equal(JSON.parse(research.content[0].text).nodes,61);
  const valid = await call('validate_unit_balance',{projectFile:input});
  assert.ok(!valid.isError); assert.equal(JSON.parse(valid.content[0].text).valid,true);
  const exported = await call('export_unit_charts',{projectFile:input,releaseKey:id});
  assert.ok(!exported.isError,exported.content[0].text);
  const bundle = JSON.parse(exported.content[0].text);
  assert.equal(bundle.format,'xlsx');
  const plan = JSON.parse((await call('plan_unit_chart_deployment',{directory:bundle.directory})).content[0].text);
  assert.equal(plan.environment,'DEV');
  assert.deepEqual(plan.charts.map(c => c.targetChartName),['DEV_Units','DEV_BaseStats','DEV_UpgradeStats']);
  assert.equal((await call('plan_unit_chart_deployment',{directory:bundle.directory,environment:'PROD'})).isError,true);
  const verified = await call('verify_chart_bundle',{directory:bundle.directory});
  assert.equal(JSON.parse(verified.content[0].text).valid,true);
  const compared = await call('compare_unit_chart',{projectFile:input,table:'Units',currentFile:path.join(bundle.directory,'Units.xlsx')});
  assert.equal(JSON.parse(compared.content[0].text).equal,true);
  const invalid = await call('validate_unit_balance',{projectFile:'does-not-exist.json'});
  assert.equal(invalid.isError,true);
  const overwrite = await call('export_unit_charts',{projectFile:input,releaseKey:id});
  assert.equal(overwrite.isError,true);
});
