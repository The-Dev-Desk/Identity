import { spawnSync } from 'node:child_process';
import { appendFileSync, existsSync, mkdtempSync, rmdirSync, rmSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { azureStatus } from './development-terraform-apply.mjs';
import {
  execute, hash, requireEnvironment, upload, validateEnvironmentInputs, verifyGuards, verifyPrivateContainer,
} from './development-terraform-plan.mjs';

const resourceName = '[a-z0-9_.()-]+';

export function validateInventory(env) {
  validateEnvironmentInputs({ ...env, COMPONENT: 'identity' }, {
    external_container_apps_environment_id: env.EXPECTED_ENVIRONMENT_ID,
  });
  if (env.DNS_RECOVERY_CONFIRMED !== 'true' || env.INVENTORY_ACCESS_CONFIRMED !== 'true' ||
      !/^[a-f0-9]{64}$/.test(env.APPROVED_INVENTORY_SHA256) ||
      hash(env.LEGACY_INVENTORY) !== env.APPROVED_INVENTORY_SHA256) {
    throw new Error('The reviewed inventory, subscription inventory access, and DNS recovery must be confirmed.');
  }
  let inventory;
  try {
    inventory = JSON.parse(env.LEGACY_INVENTORY);
  } catch {
    throw new Error('The reviewed inventory must be valid JSON.');
  }
  const legacy = env.LEGACY_ENVIRONMENT_ID.toLowerCase();
  if (!inventory || typeof inventory.environmentId !== 'string' ||
      inventory.environmentId.toLowerCase() !== legacy) {
    throw new Error('The inventory does not identify the reviewed legacy environment.');
  }
  const prefix = `/subscriptions/${env.ARM_SUBSCRIPTION_ID}/resourceGroups/${resourceName}/providers/Microsoft\\.App`;
  const patterns = {
    apps: new RegExp(`^${prefix}/containerApps/${resourceName}$`, 'i'),
    jobs: new RegExp(`^${prefix}/jobs/${resourceName}$`, 'i'),
  };
  const seen = new Set();
  for (const kind of ['apps', 'jobs', 'certificates']) {
    if (!Array.isArray(inventory[kind])) throw new Error('The inventory must list applications, jobs, and certificates.');
    for (const id of inventory[kind]) {
      if (typeof id !== 'string' || seen.has(id.toLowerCase()) ||
          (kind === 'certificates'
            ? !id.toLowerCase().startsWith(`${legacy}/managedcertificates/`) ||
              !new RegExp(`^${resourceName}$`, 'i').test(id.slice(legacy.length + '/managedCertificates/'.length))
            : !patterns[kind].test(id))) {
        throw new Error('An inventory resource ID is invalid or duplicated.');
      }
      seen.add(id.toLowerCase());
    }
  }
  return inventory;
}

export function verifyInventory(inventory, apps, jobs, certificates, resources) {
  const legacy = inventory.environmentId.toLowerCase();
  const selected = (items) => {
    if (!Array.isArray(items)) throw new Error('Subscription-wide workload inventory could not be verified.');
    return items.filter((item) => {
      const environments = [item?.environmentId, item?.managedEnvironmentId]
        .filter((id) => typeof id === 'string' && id.length > 0);
      if (typeof item?.id !== 'string' || environments.length === 0 ||
          environments.some((id) => id.toLowerCase() !== environments[0].toLowerCase())) {
        throw new Error('Subscription-wide workload inventory could not be verified.');
      }
      return environments[0].toLowerCase() === legacy;
    }).map((item) => item.id);
  };
  const equal = (expected, actual) => {
    const normalize = (items) => items.map((item) => item.toLowerCase()).sort();
    return JSON.stringify(normalize(expected)) === JSON.stringify(normalize(actual));
  };
  if (!Array.isArray(certificates) || certificates.some((item) => typeof item?.id !== 'string') ||
      !Array.isArray(resources) || resources.some((item) => typeof item?.id !== 'string') ||
      !equal(inventory.apps, selected(apps)) || !equal(inventory.jobs, selected(jobs)) ||
      !equal(inventory.certificates, certificates.map((item) => item.id)) ||
      !equal(inventory.certificates, resources.map((item) => item.id)
        .filter((id) => id.toLowerCase().startsWith(`${legacy}/`)))) {
    throw new Error('The live legacy inventory differs from the reviewed inventory.');
  }
}

export async function waitForEnvironmentDeletion(id, token, status, deadline, delay = (ms) => new Promise((resolve) => setTimeout(resolve, ms)), now = Date.now) {
  while (now() < deadline) {
    const result = await status(id, token, Math.min(20_000, deadline - now()));
    if (result === 404 && now() < deadline) return;
    if (now() >= deadline) break;
    if (result !== 200) throw new Error('Legacy environment deletion status could not be verified.');
    await delay(Math.min(30_000, Math.max(0, deadline - now())));
  }
  throw new Error('Legacy environment deletion did not finish within the workflow deadline.');
}

export async function runTeardown(env = process.env, runner = spawnSync, status = azureStatus, delay, now = Date.now) {
  requireEnvironment(env, [
    'SOURCE_REPOSITORY', 'SOURCE_COMMIT', 'WORKFLOW_COMMIT', 'WORKFLOW_TOKEN', 'GITHUB_REPOSITORY',
    'GITHUB_WORKSPACE', 'GITHUB_RUN_ID', 'GITHUB_RUN_ATTEMPT', 'RUNNER_TEMP', 'GH_TOKEN',
    'ARM_SUBSCRIPTION_ID', 'DIAGNOSTIC_ACCOUNT', 'DIAGNOSTIC_CONTAINER', 'LEGACY_ENVIRONMENT_ID',
    'EXPECTED_ENVIRONMENT_ID', 'LEGACY_INVENTORY', 'APPROVED_INVENTORY_SHA256',
    'DNS_RECOVERY_CONFIRMED', 'INVENTORY_ACCESS_CONFIRMED', 'TEARDOWN_DEADLINE_UNIX_MS',
  ]);
  if (!/^[0-9]+$/.test(env.GITHUB_RUN_ID) || !/^[0-9]+$/.test(env.GITHUB_RUN_ATTEMPT)) {
    throw new Error('Invalid workflow run identity.');
  }
  const inventory = validateInventory(env);
  const deadline = Number(env.TEARDOWN_DEADLINE_UNIX_MS);
  if (!Number.isSafeInteger(deadline) || deadline > now() + 50 * 60 * 1000 + 60_000) {
    throw new Error('Invalid teardown deadline.');
  }
  const work = mkdtempSync(path.join(env.RUNNER_TEMP, 'development-teardown-'));
  const log = path.join(work, 'diagnostic.txt');
  const source = path.join(env.GITHUB_WORKSPACE, 'terraform-source');
  const prefix = `teardown/${env.GITHUB_RUN_ID}-${env.GITHUB_RUN_ATTEMPT}`;
  const diagnosticEnv = { ...env, COMPONENT: 'identity', PLAN_ACCOUNT: env.DIAGNOSTIC_ACCOUNT, PLAN_CONTAINER: env.DIAGNOSTIC_CONTAINER };
  const remaining = () => {
    const ms = deadline - now();
    if (ms <= 0) throw new Error('Teardown exceeded its workflow deadline.');
    return ms;
  };
  const boundedRunner = (command, args, options) => runner(command, args, { ...options, timeout: remaining() });
  const diagnosticRunner = (command, args, options) => runner(command, args, { ...options, timeout: 60_000 });
  let diagnosticsSafe = false;
  writeFileSync(log, '', { mode: 0o600 });
  try {
    verifyPrivateContainer(env, env.DIAGNOSTIC_ACCOUNT, env.DIAGNOSTIC_CONTAINER, log, boundedRunner);
    diagnosticsSafe = true;
    verifyGuards(diagnosticEnv, source, 'development-terraform-apply', log, boundedRunner);
    const token = boundedRunner('az', [
      'account', 'get-access-token', '--resource', 'https://management.azure.com/', '--query', 'accessToken', '--output', 'tsv',
    ], { env, encoding: 'utf8' });
    if (token.error || token.status !== 0 || !token.stdout?.trim()) {
      throw new Error('Azure environment verification authentication failed.');
    }
    const checkEnvironments = async () => {
      if (await status(env.LEGACY_ENVIRONMENT_ID, token.stdout.trim(), Math.min(20_000, remaining())) !== 200 ||
          await status(env.EXPECTED_ENVIRONMENT_ID, token.stdout.trim(), Math.min(20_000, remaining())) !== 404) {
        throw new Error('The legacy environment must exist and the replacement must not exist.');
      }
    };
    await checkEnvironments();
    const az = (args) => execute('az', [...args, '--subscription', env.ARM_SUBSCRIPTION_ID, '--only-show-errors'], { env }, log, boundedRunner);
    const list = (args) => JSON.parse(az([...args, '--output', 'json']));
    const match = /^\/subscriptions\/[^/]+\/resourceGroups\/([^/]+)\/providers\/Microsoft\.App\/managedEnvironments\/([^/]+)$/i.exec(env.LEGACY_ENVIRONMENT_ID);
    const checkInventory = () => verifyInventory(inventory,
      list(['containerapp', 'list', '--query', '[].{id:id,environmentId:properties.environmentId,managedEnvironmentId:properties.managedEnvironmentId}']),
      list(['containerapp', 'job', 'list', '--query', '[].{id:id,environmentId:properties.environmentId,managedEnvironmentId:properties.managedEnvironmentId}']),
      list(['containerapp', 'env', 'certificate', 'list', '--resource-group', match[1], '--name', match[2], '--query', '[].{id:id}']),
      list(['resource', 'list', '--resource-group', match[1], '--query', '[].{id:id}']));
    checkInventory();
    upload(diagnosticEnv, log, `${prefix}-preflight.txt`, log, boundedRunner);
    verifyGuards(diagnosticEnv, source, 'development-terraform-apply', log, boundedRunner);
    await checkEnvironments();
    checkInventory();
    for (const id of inventory.apps) az(['containerapp', 'delete', '--ids', id, '--yes', '--output', 'none']);
    for (const id of inventory.jobs) az(['containerapp', 'job', 'delete', '--ids', id, '--yes', '--output', 'none']);
    for (const id of inventory.certificates) {
      az(['containerapp', 'env', 'certificate', 'delete', '--resource-group', match[1], '--name', match[2], '--certificate', id, '--yes', '--output', 'none']);
    }
    az(['containerapp', 'env', 'delete', '--ids', env.LEGACY_ENVIRONMENT_ID, '--yes', '--no-wait', '--output', 'none']);
    await waitForEnvironmentDeletion(env.LEGACY_ENVIRONMENT_ID, token.stdout.trim(), status, deadline, delay, now);
    upload(diagnosticEnv, log, `${prefix}-result.txt`, log, diagnosticRunner);
    console.log('The reviewed legacy environment was removed. Deploy and verify the replacement separately.');
  } catch (error) {
    appendFileSync(log, `${error.message}\n`, { mode: 0o600 });
    if (diagnosticsSafe) {
      try {
        upload(diagnosticEnv, log, `${prefix}-failure.txt`, log, diagnosticRunner);
        console.error('Teardown did not complete; inspect the restricted diagnostic and re-inventory before retrying.');
      } catch {
        console.error('Teardown did not complete and its restricted diagnostic could not be uploaded.');
      }
    } else {
      console.error('Teardown stopped before private diagnostic storage could be verified.');
    }
    process.exitCode = 1;
  } finally {
    if (existsSync(log)) rmSync(log);
    rmdirSync(work);
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  await runTeardown();
}
