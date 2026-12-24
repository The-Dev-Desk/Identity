import { spawnSync } from 'node:child_process';
import { request } from 'node:https';
import {
  appendFileSync, existsSync, mkdtempSync, readFileSync, rmdirSync, rmSync, writeFileSync,
} from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import {
  execute, hash, prepareInputs, requireEnvironment, roots, selectPrivateInputs, stateBackendComponents, stateBackendGroupComponents,
  upload, validateEnvironmentInputs, verifyGuards, verifyPrivateContainer,
} from './development-terraform-plan.mjs';

const protectedTypes = new Set([
  'azurerm_resource_group', 'azurerm_key_vault', 'azurerm_key_vault_secret',
  'azurerm_log_analytics_workspace', 'azurerm_mssql_database', 'azurerm_mssql_server',
  'azurerm_storage_account', 'azurerm_storage_container', 'azurerm_virtual_network',
]);

export function validatePlanChanges(plan, component) {
  if (!Array.isArray(plan?.resource_changes)) throw new Error('The saved plan has no resource change list.');
  if (stateBackendGroupComponents.includes(component) && plan.resource_changes.length !== 1) {
    throw new Error('The state backend group plan must create exactly one resource group.');
  }
  for (const resource of plan.resource_changes) {
    if (typeof resource.type !== 'string' || !Array.isArray(resource.change?.actions) ||
        resource.change.actions.length === 0 ||
        resource.change.actions.some((action) => !['no-op', 'read', 'create', 'update', 'delete', 'forget'].includes(action))) {
      throw new Error('The saved plan contains an invalid resource change.');
    }
    if (stateBackendComponents.includes(component) &&
        (resource.change.importing != null ||
         resource.change.actions.some((action) => !['no-op', 'read', 'create'].includes(action)))) {
      throw new Error('The state backend plan must not import, update, delete, or forget resources.');
    }
    if (stateBackendGroupComponents.includes(component) &&
        (resource.mode !== 'managed' || resource.type !== 'azurerm_resource_group' ||
         resource.address !== 'azurerm_resource_group.backend' ||
         resource.change.actions.length !== 1 || resource.change.actions[0] !== 'create')) {
      throw new Error('The state backend group plan must create exactly one resource group.');
    }
    if (!resource.change.actions.some((action) => action === 'delete' || action === 'forget')) continue;
    if (protectedTypes.has(resource.type)) throw new Error('The saved plan would delete a protected foundation resource.');
    if (resource.type === 'azapi_resource') {
      const type = resource.change.before?.type;
      if (typeof type !== 'string' ||
          /^Microsoft\.Sql\/servers(?:\/databases)?(?:@|$)/i.test(type) ||
          /^Microsoft\.KeyVault\/vaults(?:@|$)/i.test(type) ||
          /^Microsoft\.OperationalInsights\/workspaces(?:@|$)/i.test(type) ||
          /^Microsoft\.Storage\/storageAccounts(?:@|$)/i.test(type)) {
        throw new Error('The saved plan would delete an unknown or protected AzAPI resource.');
      }
    }
  }
}

export function validateBinding(env, metadata, contents, prepared, lock, createdAt, now = Date.now()) {
  if (!/^[0-9]+-[0-9]+$/.test(env.APPROVED_PLAN_RUN) ||
      !/^[a-f0-9]{64}$/.test(env.APPROVED_PLAN_SHA256) ||
      !/^[a-f0-9]{64}$/.test(env.APPROVED_METADATA_SHA256)) {
    throw new Error('The reviewed plan run and both SHA-256 values are required.');
  }
  const created = Date.parse(createdAt);
  if (!Number.isFinite(created) || created > now + 300_000 || now - created > 86_400_000) {
    throw new Error('The saved plan is older than 24 hours or has an invalid creation time.');
  }
  if (hash(contents.metadata) !== env.APPROVED_METADATA_SHA256 ||
      hash(contents.plan) !== env.APPROVED_PLAN_SHA256 ||
      metadata.planSha256 !== env.APPROVED_PLAN_SHA256 ||
      metadata.textSha256 !== hash(contents.text) ||
      metadata.component !== env.COMPONENT ||
      metadata.sourceRepository !== env.SOURCE_REPOSITORY ||
      metadata.sourceCommit !== env.SOURCE_COMMIT ||
      metadata.workflowCommit !== env.WORKFLOW_COMMIT ||
      metadata.variablesSha256 !== hash(JSON.stringify(prepared.variables)) ||
      metadata.importsSha256 !== hash(JSON.stringify(prepared.imports)) ||
      metadata.backendSha256 !== hash(JSON.stringify([env.ARM_SUBSCRIPTION_ID, env.STATE_ACCOUNT, env.STATE_CONTAINER, env.STATE_KEY])) ||
      metadata.lockSha256 !== hash(lock) ||
      metadata.legacyEnvironmentId !== env.LEGACY_ENVIRONMENT_ID ||
      metadata.expectedEnvironmentId !== env.EXPECTED_ENVIRONMENT_ID) {
    throw new Error('The saved plan, reviewed metadata, source, inputs, or backend do not match.');
  }
}

export function azureStatus(id, token, timeoutMs = 20_000, requestFn = request) {
  return new Promise((resolve, reject) => {
    if (!Number.isFinite(timeoutMs) || timeoutMs <= 0) {
      reject(new Error('Azure environment check timed out.'));
      return;
    }
    let timer;
    let settled = false;
    const finish = (error, code) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      if (error) reject(error);
      else resolve(code);
    };
    const url = new URL(`https://management.azure.com${id}?api-version=2024-03-01`);
    const req = requestFn(url, { method: 'GET', headers: { Authorization: `Bearer ${token}` }, timeout: timeoutMs }, (res) => {
      res.on('aborted', () => finish(new Error('Azure environment response was interrupted.')));
      res.on('error', () => finish(new Error('Azure environment response was interrupted.')));
      res.on('close', () => {
        if (!res.complete) finish(new Error('Azure environment response was interrupted.'));
      });
      res.on('end', () => finish(null, res.statusCode));
      res.resume();
    });
    timer = setTimeout(() => req.destroy(new Error('Azure environment check timed out.')), timeoutMs);
    req.on('timeout', () => req.destroy(new Error('Azure environment check timed out.')));
    req.on('error', () => finish(new Error('Azure environment check failed.')));
    req.end();
  });
}

export async function verifyNoOverlap(env, runner, log, status) {
  const tokenResult = runner('az', [
    'account', 'get-access-token', '--resource', 'https://management.azure.com/',
    '--query', 'accessToken', '--output', 'tsv',
  ], { env, encoding: 'utf8' });
  if (tokenResult.error || tokenResult.status !== 0 || !tokenResult.stdout?.trim()) {
    if (tokenResult.stderr) appendFileSync(log, tokenResult.stderr, { mode: 0o600 });
    throw new Error('Azure environment verification authentication failed.');
  }
  const token = tokenResult.stdout.trim();
  const legacy = await status(env.LEGACY_ENVIRONMENT_ID, token);
  if (legacy !== 404) throw new Error('The old environment still exists or its absence could not be verified.');
  const replacement = await status(env.EXPECTED_ENVIRONMENT_ID, token);
  if (['accounts', 'foundation', ...stateBackendComponents].includes(env.COMPONENT) ? ![200, 404].includes(replacement) : replacement !== 200) {
    throw new Error('The replacement environment is unavailable or its status could not be verified.');
  }
}

export async function runApply(env = process.env, runner = spawnSync, status = azureStatus) {
  const [variables, imports] = selectPrivateInputs(env);
  requireEnvironment({ ...env, PRIVATE_TFVARS: variables, PRIVATE_IMPORTS: imports }, [
    'COMPONENT', 'CAPACITY_MODE', 'SOURCE_REPOSITORY', 'SOURCE_COMMIT', 'WORKFLOW_COMMIT', 'WORKFLOW_TOKEN',
    'GITHUB_REPOSITORY', 'GITHUB_WORKSPACE', 'GITHUB_RUN_ID', 'GITHUB_RUN_ATTEMPT',
    'RUNNER_TEMP', 'GH_TOKEN', 'ARM_CLIENT_ID', 'ARM_TENANT_ID', 'ARM_SUBSCRIPTION_ID',
    'STATE_ACCOUNT', 'STATE_CONTAINER', 'STATE_KEY', 'PLAN_ACCOUNT', 'PLAN_CONTAINER',
    'DIAGNOSTIC_ACCOUNT', 'DIAGNOSTIC_CONTAINER', 'PRIVATE_TFVARS', 'PRIVATE_IMPORTS',
    'APPROVED_PLAN_RUN', 'APPROVED_PLAN_SHA256',
    'APPROVED_METADATA_SHA256', 'LEGACY_ENVIRONMENT_ID', 'EXPECTED_ENVIRONMENT_ID',
  ]);
  if (!/^[0-9]+$/.test(env.GITHUB_RUN_ID) || !/^[0-9]+$/.test(env.GITHUB_RUN_ATTEMPT) ||
      !/^[0-9]+-[0-9]+$/.test(env.APPROVED_PLAN_RUN)) {
    throw new Error('Invalid workflow or reviewed plan run identity.');
  }
  const prepared = prepareInputs(env.COMPONENT, env.ARM_SUBSCRIPTION_ID, variables, imports, env.CAPACITY_MODE);
  validateEnvironmentInputs(env, prepared.variables);
  const work = mkdtempSync(path.join(env.RUNNER_TEMP, 'development-apply-'));
  const log = path.join(work, 'diagnostic.txt');
  const binary = path.join(work, 'plan.tfplan');
  const text = path.join(work, 'plan.txt');
  const metadataFile = path.join(work, 'metadata.json');
  const source = path.join(env.GITHUB_WORKSPACE, 'terraform-source');
  const root = path.join(source, ...roots[env.COMPONENT]);
  const importFile = path.join(root, 'zz-development-imports.tf.json');
  const prefix = `${env.COMPONENT}/${env.APPROVED_PLAN_RUN}`;
  const diagnostic = `${env.COMPONENT}/${env.GITHUB_RUN_ID}-${env.GITHUB_RUN_ATTEMPT}-apply-diagnostic.txt`;
  let importCreated = false;
  let diagnosticsSafe = false;
  writeFileSync(log, '', { mode: 0o600 });
  try {
    verifyPrivateContainer(env, env.DIAGNOSTIC_ACCOUNT, env.DIAGNOSTIC_CONTAINER, log, runner);
    diagnosticsSafe = true;
    verifyPrivateContainer(env, env.PLAN_ACCOUNT, env.PLAN_CONTAINER, log, runner);
    verifyGuards(env, source, 'development-terraform-apply', log, runner);
    if (existsSync(importFile)) throw new Error('The generated import file already exists.');
    const az = (args) => execute('az', args, { env }, log, runner);
    const blob = (args) => [
      'storage', 'blob', ...args, '--account-name', env.PLAN_ACCOUNT,
      '--container-name', env.PLAN_CONTAINER, '--auth-mode', 'login', '--only-show-errors',
    ];
    const created = az(blob(['show', '--name', `${prefix}.tfplan`, '--query', 'properties.creationTime', '--output', 'tsv']));
    for (const [suffix, file] of [['tfplan', binary], ['txt', text], ['json', metadataFile]]) {
      az(blob(['download', '--name', `${prefix}.${suffix}`, '--file', file, '--output', 'none']));
    }
    const contents = { plan: readFileSync(binary), text: readFileSync(text), metadata: readFileSync(metadataFile) };
    const metadata = JSON.parse(contents.metadata.toString('utf8'));
    validateBinding(env, metadata, contents, prepared, readFileSync(path.join(root, '.terraform.lock.hcl')), created);
    writeFileSync(importFile, JSON.stringify(prepared.imports), { mode: 0o600, flag: 'wx' });
    importCreated = true;
    const tf = (args) => execute('terraform', [`-chdir=${root}`, ...args], { env }, log, runner);
    tf([
      'init', '-reconfigure', '-input=false', '-lockfile=readonly', '-no-color',
      `-backend-config=storage_account_name=${env.STATE_ACCOUNT}`,
      `-backend-config=container_name=${env.STATE_CONTAINER}`,
      `-backend-config=key=${env.STATE_KEY}`,
    ]);
    const show = (format) => {
      const result = runner('terraform', [`-chdir=${root}`, 'show', format, binary], {
        env, encoding: 'utf8', maxBuffer: 64 * 1024 * 1024,
      });
      if (result.stderr) appendFileSync(log, result.stderr, { mode: 0o600 });
      if (result.error || result.status !== 0) throw new Error('The saved plan could not be inspected.');
      return result.stdout;
    };
    if (hash(show('-no-color')) !== metadata.textSha256) {
      throw new Error('The reviewed text does not match the saved plan.');
    }
    validatePlanChanges(JSON.parse(show('-json')), env.COMPONENT);
    await verifyNoOverlap(env, runner, log, status);
    verifyGuards(env, source, 'development-terraform-apply', log, runner);
    tf(['apply', '-input=false', '-lock-timeout=5m', '-no-color', binary]);
    console.log('The reviewed saved plan was applied. Verify workload health separately.');
  } catch (error) {
    appendFileSync(log, `${error.message}\n`, { mode: 0o600 });
    if (diagnosticsSafe) {
      try {
        upload({ ...env, PLAN_ACCOUNT: env.DIAGNOSTIC_ACCOUNT, PLAN_CONTAINER: env.DIAGNOSTIC_CONTAINER }, log, diagnostic, log, runner);
        console.error('Apply failed; inspect the restricted diagnostic for this run.');
      } catch {
        console.error('Apply failed and its restricted diagnostic could not be uploaded.');
      }
    } else {
      console.error('Apply failed before private diagnostic storage could be verified; no diagnostic was uploaded.');
    }
    process.exitCode = 1;
  } finally {
    if (importCreated) rmSync(importFile);
    for (const file of [binary, text, metadataFile, log]) {
      if (existsSync(file)) rmSync(file);
    }
    rmdirSync(work);
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  await runApply();
}
