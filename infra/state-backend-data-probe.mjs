import { randomUUID } from 'node:crypto';
import { spawnSync } from 'node:child_process';
import { pathToFileURL } from 'node:url';
import { prepareInputs } from './development-terraform-plan.mjs';
import { tokenIdentity, verifyProtection } from './state-backend-rbac-probe.mjs';

const contributor = 'ba92f5b4-2d11-453d-a403-e96b0029c9fe';
const reader = '2a2b9908-6ea1-4ae2-8e65-a410df84e7d1';
const guid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i;
const suffix = (value) => String(value ?? '').split('/').at(-1).toLowerCase();

export function probeConfiguration(env, principal) {
  if (!['plan', 'apply'].includes(env.PROBE_IDENTITY) || !guid.test(principal ?? '')) {
    throw new Error('Invalid probe identity.');
  }
  const { variables } = prepareInputs('state-backend', env.ARM_SUBSCRIPTION_ID, env.PRIVATE_TFVARS, '[]', 'not-applicable');
  const account = variables.storage_account_name;
  const containers = variables.containers;
  if (!/^[a-z0-9]{3,24}$/.test(account ?? '') || !Array.isArray(containers) ||
      containers.length !== 3 || new Set(containers).size !== 3 ||
      containers.some((name) => typeof name !== 'string' || !/^[a-z0-9](?:[a-z0-9-]{1,61}[a-z0-9])$/.test(name)) ||
      !containers.includes(env.STATE_CONTAINER) || !containers.includes(env.PLAN_CONTAINER) ||
      env.STATE_CONTAINER === env.PLAN_CONTAINER) {
    throw new Error('Invalid reviewed replacement account or container configuration.');
  }
  const diagnostic = containers.find((name) => name !== env.STATE_CONTAINER && name !== env.PLAN_CONTAINER);
  if (!['true', 'false'].includes(env.VERIFY_BACKEND_CONFIGURATION)) throw new Error('Invalid backend verification mode.');
  if (env.VERIFY_BACKEND_CONFIGURATION === 'true' &&
      (env.STATE_ACCOUNT !== account || env.PLAN_ACCOUNT !== account ||
       (env.PROBE_IDENTITY === 'apply' &&
        (env.DIAGNOSTIC_ACCOUNT !== account || env.DIAGNOSTIC_CONTAINER !== diagnostic)))) {
    throw new Error('Active backend configuration does not match the reviewed replacement.');
  }
  const expected = env.PROBE_IDENTITY === 'plan'
    ? new Map([[env.STATE_CONTAINER, contributor], [env.PLAN_CONTAINER, contributor]])
    : new Map([[env.STATE_CONTAINER, contributor], [env.PLAN_CONTAINER, reader], [diagnostic, contributor]]);
  if (!variables.role_assignments || typeof variables.role_assignments !== 'object' || Array.isArray(variables.role_assignments)) {
    throw new Error('Reviewed role assignments are missing.');
  }
  const assignments = Object.values(variables.role_assignments)
    .filter((entry) => String(entry.principal_id).toLowerCase() === principal.toLowerCase());
  if (assignments.length !== expected.size || assignments.some((entry) => expected.get(entry.container) !== suffix(entry.role_definition_id)) ||
      new Set(assignments.map((entry) => entry.container)).size !== expected.size) {
    throw new Error('Authenticated identity does not match the reviewed role matrix.');
  }
  return { account, containers, expected };
}

export async function probeDataAccess(env, principal, request, newId = randomUUID) {
  const { account, containers, expected } = probeConfiguration(env, principal);
  if (!/^[0-9]+$/.test(env.GITHUB_RUN_ID ?? '') || !/^[0-9]+$/.test(env.GITHUB_RUN_ATTEMPT ?? '')) {
    throw new Error('Invalid workflow run identity.');
  }
  const canary = `data-access-canary-${env.GITHUB_RUN_ID}-${env.GITHUB_RUN_ATTEMPT}.txt`;
  const requestBlob = (method, container, name, headers = {}, body) => request(method,
    `https://${account}.blob.core.windows.net/${container}/${name}`, headers, body);
  if (env.PROBE_IDENTITY === 'apply') {
    console.log(`Shared probe canary: ${env.PLAN_CONTAINER}/${canary}`);
    const read = await requestBlob('GET', env.PLAN_CONTAINER, canary);
    if (read.status !== 200 || read.body !== 'non-sensitive shared access probe') {
      throw new Error('Apply identity cannot read the plan canary.');
    }
    const denied = await requestBlob('DELETE', env.PLAN_CONTAINER, canary);
    if (denied.status !== 403) throw new Error(`Unexpected plan canary delete result: ${denied.status}; inspect and clean it up.`);
  }
  for (const container of containers) {
    const role = expected.get(container);
    const listing = await request('GET', `https://${account}.blob.core.windows.net/${container}?restype=container&comp=list&maxresults=1`);
    const expectedStatus = role ? 200 : 403;
    if (listing.status !== expectedStatus) throw new Error(`Unexpected list access to ${container}: ${listing.status}.`);
    const id = newId();
    if (!guid.test(id)) throw new Error('Invalid disposable blob ID.');
    const name = `data-access-probe-${id}.txt`;
    console.log(`Disposable probe blob: ${container}/${name}`);
    let response;
    try {
      response = await requestBlob('PUT', container, name, { 'x-ms-blob-type': 'BlockBlob', 'if-none-match': '*' }, 'non-sensitive access probe');
    } catch {
      throw new Error(`Unknown creation result for ${container}/${name}; inspect and clean it up.`);
    }
    if (response.status === 201) {
      const version = response.headers.get('x-ms-version-id');
      console.log(`Disposable probe version: ${container}/${name} ${version ?? '(missing)'}`);
      let verified = false;
      try {
        const read = await requestBlob('GET', container, name);
        verified = read.status === 200 && read.body === 'non-sensitive access probe';
      } finally {
        let removed;
        try {
          removed = await requestBlob('DELETE', container, name);
        } catch {
          throw new Error(`Unknown cleanup result for ${container}/${name}; administrator inspection is required.`);
        }
        if (removed.status !== 202) throw new Error(`Cleanup required for ${container}/${name}: ${removed.status}.`);
      }
      if (!version) throw new Error(`Version cleanup requires inspection of ${container}/${name}.`);
      if (role !== contributor) throw new Error(`Unexpected write access to ${container}; inspect its permissions.`);
      if (!verified) throw new Error(`Read-back failed for ${container}/${name}.`);
    } else if (role === contributor || response.status !== 403) {
      throw new Error(`Unexpected write result for ${container}/${name}: ${response.status}.`);
    }
  }
  if (env.PROBE_IDENTITY === 'plan') {
    console.log(`Shared probe canary: ${env.PLAN_CONTAINER}/${canary}`);
    let response;
    try {
      response = await requestBlob('PUT', env.PLAN_CONTAINER, canary,
        { 'x-ms-blob-type': 'BlockBlob', 'if-none-match': '*' }, 'non-sensitive shared access probe');
    } catch {
      throw new Error(`Unknown creation result for shared canary ${canary}; inspect and clean it up.`);
    }
    if (response.status !== 201) throw new Error(`Shared canary creation failed: ${response.status}; inspect and clean it up.`);
    const version = response.headers.get('x-ms-version-id');
    console.log(`Shared probe canary version: ${env.PLAN_CONTAINER}/${canary} ${version ?? '(missing)'}`);
    if (!version) throw new Error(`Version cleanup requires inspection of shared canary ${canary}.`);
  }
}

async function main() {
  const env = process.env;
  verifyProtection(env, spawnSync, `development-terraform-${env.PROBE_IDENTITY}`);
  const result = spawnSync('az', ['account', 'get-access-token', '--resource', 'https://storage.azure.com/', '--query', 'accessToken', '-o', 'tsv'], { encoding: 'utf8', timeout: 30000 });
  if (result.status !== 0 || !result.stdout.trim()) throw new Error('Unable to obtain a storage token.');
  const token = result.stdout.trim();
  const principal = tokenIdentity(token, env.ARM_CLIENT_ID, env.ARM_TENANT_ID);
  await probeDataAccess(env, principal, async (method, url, headers = {}, body) => {
    const response = await fetch(url, {
      method,
      headers: { authorization: `Bearer ${token}`, 'x-ms-version': '2021-12-02', 'x-ms-date': new Date().toUTCString(), ...headers },
      signal: AbortSignal.timeout(30000),
      ...(body && { body }),
    });
    const text = method === 'GET' && !url.includes('?restype=container') && response.status === 200
      ? await response.text() : '';
    return { status: response.status, headers: response.headers, body: text };
  });
  console.log('Reviewed data-plane access and denied operations verified.');
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  main().catch((error) => { console.error(error.message); process.exitCode = 1; });
}
