import { randomUUID } from 'node:crypto';
import { spawnSync } from 'node:child_process';
import { pathToFileURL } from 'node:url';
import { latestSourceRun, prepareInputs, validateProtection, validateSource, validateSourceJobs } from './development-terraform-plan.mjs';

const guid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i;
const roles = {
  reader: 'acdd72a7-3385-48ef-bd42-f606fba81ae7',
  storageContributor: '17d1049b-9a84-46fb-8f53-869881c3d3ab',
  blobReader: '2a2b9908-6ea1-4ae2-8e65-a410df84e7d1',
  blobContributor: 'ba92f5b4-2d11-453d-a403-e96b0029c9fe',
  rbacAdministrator: 'f58310d9-a9f6-439a-9e8d-f62e7b41a168',
};

const suffix = (value) => String(value ?? '').split('/').at(-1).toLowerCase();
const same = (left, right) => String(left).toLowerCase() === String(right).toLowerCase();

export function delegationCondition(assignments, recovery = false) {
  if (!assignments || typeof assignments !== 'object' || Array.isArray(assignments)) {
    throw new Error('Reviewed role assignments are required.');
  }
  if (typeof recovery !== 'boolean') throw new Error('Invalid delegation condition mode.');
  const requiredRoles = recovery ? [roles.blobContributor] : [roles.blobReader, roles.blobContributor];
  const allowed = new Map();
  for (const assignment of Object.values(assignments)) {
    const role = suffix(assignment.role_definition_id);
    const principal = String(assignment.principal_id).toLowerCase();
    if (![roles.blobReader, roles.blobContributor].includes(role) || !guid.test(principal)) {
      throw new Error('Only reviewed blob roles and valid principals may be delegated.');
    }
    if (!allowed.has(role)) allowed.set(role, new Set());
    allowed.get(role).add(principal);
  }
  if (allowed.size !== requiredRoles.length || requiredRoles.some((role) => !allowed.has(role))) {
    throw new Error('The reviewed blob roles do not match this probe.');
  }
  const clause = (source) => [...allowed.entries()].sort().map(([role, principals]) =>
    `(@${source}[Microsoft.Authorization/roleAssignments:RoleDefinitionId] ForAnyOfAnyValues:GuidEquals {${role}} AND ` +
    `@${source}[Microsoft.Authorization/roleAssignments:PrincipalId] ForAnyOfAnyValues:GuidEquals {${[...principals].sort().join(', ')}})`
  ).join(' OR ');
  return `((!(ActionMatches{'Microsoft.Authorization/roleAssignments/write'})) OR (${clause('Request')})) AND ` +
    `((!(ActionMatches{'Microsoft.Authorization/roleAssignments/delete'})) OR (${clause('Resource')}))`;
}

export async function probe(env, request, tokenObjectId, newId = randomUUID) {
  const component = env.PROBE_COMPONENT || 'state-backend';
  if (!['state-backend', 'state-recovery'].includes(component)) throw new Error('Invalid delegation probe component.');
  const recovery = component === 'state-recovery';
  const { variables } = prepareInputs(component, env.ARM_SUBSCRIPTION_ID, env.PRIVATE_TFVARS, '[]', 'not-applicable');
  if (!guid.test(variables.subscription_id ?? '') ||
      !same(variables.subscription_id, env.ARM_SUBSCRIPTION_ID) ||
      !/^[a-z0-9_.()-]{1,90}$/i.test(variables.resource_group_name ?? '')) {
    throw new Error('Invalid or mismatched subscription or resource group.');
  }
  const condition = delegationCondition(variables.role_assignments, recovery);
  const reviewed = Object.values(variables.role_assignments);
  const recoveryTarget = recovery ? reviewed[0]?.principal_id : undefined;
  if (recovery && (reviewed.length !== 1 || !guid.test(recoveryTarget ?? ''))) {
    throw new Error('The probe identities do not match the reviewed role matrix.');
  }
  const scope = `/subscriptions/${variables.subscription_id}/resourceGroups/${variables.resource_group_name}`;
  const list = async (path) => {
    const response = await request('GET', path);
    if (response.status !== 200 || !Array.isArray(response.body?.value) || response.body.nextLink) {
      throw new Error('Azure inventory was unavailable or incomplete.');
    }
    return response.body.value;
  };
  if ((await list(`${scope}/resources?api-version=2021-04-01`)).length !== 0) {
    throw new Error('The probe requires an empty dedicated resource group.');
  }
  const assignments = (await list(`${scope}/providers/Microsoft.Authorization/roleAssignments?api-version=2022-04-01`))
    .filter((entry) => same(entry.properties?.scope, scope));
  const withRole = (role) => assignments.filter((entry) => suffix(entry.properties.roleDefinitionId) === role);
  const storageAdmins = withRole(roles.storageContributor);
  const ordinaryReaders = withRole(roles.reader);
  if (storageAdmins.length !== 1 || ordinaryReaders.length !== (recovery ? 3 : 2)) {
    throw new Error('Expected bootstrap and probe assignments are missing or ambiguous.');
  }
  const apply = storageAdmins[0].properties.principalId.toLowerCase();
  const decoyRole = recovery ? roles.blobContributor : roles.blobReader;
  const planReaders = ordinaryReaders.filter((entry) =>
    !same(entry.properties.principalId, apply) &&
    withRole(decoyRole).some((decoy) => same(decoy.properties.principalId, entry.properties.principalId)));
  const planReader = planReaders[0];
  const applyReader = ordinaryReaders.find((entry) => same(entry.properties.principalId, apply));
  const targetReader = recovery && ordinaryReaders.find((entry) => same(entry.properties.principalId, recoveryTarget));
  const plan = planReader?.properties.principalId.toLowerCase();
  if (planReaders.length !== 1 || !guid.test(apply) || !guid.test(plan ?? '') || !applyReader || (recovery && !targetReader)) {
    throw new Error('Cannot identify the probe principals.');
  }
  if (!guid.test(tokenObjectId ?? '') || !same(tokenObjectId, apply)) {
    throw new Error('The authenticated identity is not the expected apply principal.');
  }
  const blobDecoys = withRole(decoyRole).filter((entry) => same(entry.properties.principalId, plan));
  const delegation = withRole(roles.rbacAdministrator).filter((entry) => same(entry.properties.principalId, apply));
  if (blobDecoys.length !== 1 || delegation.length !== 1 ||
      delegation[0].properties.conditionVersion !== '2.0' || delegation[0].properties.condition !== condition) {
    throw new Error('Probe decoy or exact conditional delegation is missing.');
  }
  const isReviewed = (principal, role) => reviewed.some((item) =>
    same(item.principal_id, principal) && suffix(item.role_definition_id) === role);
  const target = recovery ? recoveryTarget : apply;
  const targetRole = recovery ? roles.blobContributor : roles.blobReader;
  if (recovery
    ? reviewed.length !== 1 || !guid.test(target ?? '') || same(target, apply) || same(target, plan) ||
      !isReviewed(target, targetRole) || isReviewed(plan, targetRole)
    : !isReviewed(apply, targetRole) || isReviewed(plan, targetRole)) {
    throw new Error('The probe identities do not match the reviewed role matrix.');
  }
  const assignmentPath = (id) => `${scope}/providers/Microsoft.Authorization/roleAssignments/${id}?api-version=2022-04-01`;
  const payload = (principal, role, principalType = 'ServicePrincipal') => ({ properties: {
    principalId: principal,
    principalType,
    roleDefinitionId: `/subscriptions/${variables.subscription_id}/providers/Microsoft.Authorization/roleDefinitions/${role}`,
  } });
  const id = newId();
  if (!guid.test(id)) throw new Error('Invalid disposable assignment ID.');
  console.log(`Disposable probe assignment ID: ${id}`);
  let allowed;
  try {
    allowed = await request('PUT', assignmentPath(id), payload(target, targetRole, recovery ? 'User' : 'ServicePrincipal'));
  } catch {
    throw new Error(`Assignment ${id} has an unknown creation result; administrator inspection is required.`);
  }
  if (![200, 201].includes(allowed.status)) throw new Error(`Allowed assignment creation failed (${allowed.status}); inspect assignment ${id}.`);
  let removed;
  try {
    removed = await request('DELETE', assignmentPath(id));
  } catch {
    throw new Error(`Assignment ${id} has an unknown cleanup result; administrator inspection is required.`);
  }
  if (![200, 204].includes(removed.status)) {
    throw new Error(`Disposable assignment ${id} requires administrator cleanup (${removed.status}).`);
  }
  let checkRemoved;
  try {
    checkRemoved = await request('GET', assignmentPath(id));
  } catch {
    throw new Error(`Assignment ${id} has an unknown cleanup result; administrator inspection is required.`);
  }
  if (checkRemoved.status !== 404) throw new Error(`Disposable assignment ${id} requires administrator inspection.`);
  for (const [principal, role, decoy, principalType] of [
    recovery ? [target, roles.reader, targetReader, 'User'] : [apply, roles.reader, applyReader, 'ServicePrincipal'],
    [plan, decoyRole, blobDecoys[0], 'ServicePrincipal'],
  ]) {
    const deniedId = newId();
    if (!guid.test(deniedId)) throw new Error('Invalid denied-assignment ID.');
    console.log(`Denied-write probe assignment ID: ${deniedId}`);
    let deniedWrite;
    try {
      deniedWrite = await request('PUT', assignmentPath(deniedId), payload(principal, role, principalType));
    } catch {
      throw new Error(`Assignment ${deniedId} has an unknown creation result; administrator inspection is required.`);
    }
    if (deniedWrite.status !== 403) throw new Error(`Disallowed assignment write was not denied (${deniedWrite.status}); inspect assignment ${deniedId}.`);
    const decoyId = suffix(decoy.id);
    if (!guid.test(decoyId)) throw new Error('Invalid decoy assignment ID.');
    let deniedDelete;
    try {
      deniedDelete = await request('DELETE', assignmentPath(decoyId));
    } catch {
      throw new Error(`Decoy assignment ${decoyId} has an unknown deletion result; administrator inspection is required.`);
    }
    if (deniedDelete.status !== 403) throw new Error(`Disallowed assignment delete was not denied (${deniedDelete.status}).`);
    const checkDecoy = await request('GET', assignmentPath(decoyId));
    if (checkDecoy.status !== 200 || !same(checkDecoy.body?.properties?.scope, scope) ||
        !same(checkDecoy.body?.properties?.principalId, principal) ||
        suffix(checkDecoy.body?.properties?.roleDefinitionId) !== role) {
      throw new Error('The denied-operation decoy could not be verified.');
    }
  }
}

export function tokenIdentity(token, clientId, tenantId) {
  let claims;
  try {
    const parts = token.split('.');
    if (parts.length !== 3) throw new Error();
    claims = JSON.parse(Buffer.from(parts[1], 'base64url').toString('utf8'));
  } catch {
    throw new Error('Unable to identify the authenticated Azure principal.');
  }
  if (!guid.test(claims.oid ?? '') || !guid.test(clientId ?? '') || !guid.test(tenantId ?? '') ||
      !same(claims.appid ?? claims.azp, clientId) || !same(claims.tid, tenantId)) {
    throw new Error('The Azure token does not match the configured client and tenant.');
  }
  return claims.oid;
}

export function verifyProtection(env, runner = spawnSync, environmentName = 'development-terraform-apply') {
  if (!['development-terraform-plan', 'development-terraform-apply'].includes(environmentName)) {
    throw new Error('Invalid protected probe environment.');
  }
  const command = (args) => {
    const result = runner(args[0], args.slice(1), { encoding: 'utf8', env, timeout: 30000 });
    if (result.status !== 0) throw new Error('Unable to verify the workflow source and protection.');
    return result.stdout.trim();
  };
  if (env.GITHUB_REF !== 'refs/heads/main' || !env.GITHUB_REPOSITORY || !env.GH_TOKEN) {
    throw new Error('The protected probe must run from the repository main branch.');
  }
  const checkedOut = command(['git', 'rev-parse', 'HEAD']);
  const main = command(['gh', 'api', `repos/${env.GITHUB_REPOSITORY}/git/ref/heads/main`, '--jq', '.object.sha']);
  validateSource('identity', env.GITHUB_REPOSITORY, env.WORKFLOW_COMMIT, checkedOut, main);
  const base = `repos/${env.GITHUB_REPOSITORY}/environments/${environmentName}`;
  const environment = JSON.parse(command(['gh', 'api', base]));
  const policies = JSON.parse(command(['gh', 'api', `${base}/deployment-branch-policies`]));
  validateProtection(environment, policies, env.ALLOW_DEVELOPMENT_SELF_REVIEW === 'true');
  const runs = JSON.parse(command(['gh', 'api',
    `repos/${env.GITHUB_REPOSITORY}/actions/workflows/ci.yml/runs?head_sha=${env.WORKFLOW_COMMIT}&event=push&per_page=100`]));
  const run = latestSourceRun(runs, env.WORKFLOW_COMMIT);
  const jobs = JSON.parse(command(['gh', 'api',
    `repos/${env.GITHUB_REPOSITORY}/actions/runs/${run.id}/attempts/${run.run_attempt}/jobs?per_page=100`]));
  validateSourceJobs(jobs, ['build-and-test']);
}

export async function runAuthenticatedProbe(env, token, fetcher = fetch) {
  const principalId = tokenIdentity(token, env.ARM_CLIENT_ID, env.ARM_TENANT_ID);
  await probe(env, async (method, path, body) => {
    const response = await fetcher(`https://management.azure.com${path}`, {
      method,
      headers: { authorization: `Bearer ${token}`, ...(body && { 'content-type': 'application/json' }) },
      signal: AbortSignal.timeout(30000),
      ...(body && { body: JSON.stringify(body) }),
    });
    const text = await response.text();
    let parsed;
    try { parsed = text ? JSON.parse(text) : null; } catch { throw new Error('Azure returned an invalid response.'); }
    return { status: response.status, body: parsed };
  }, principalId);
}

async function main() {
  verifyProtection(process.env);
  const result = spawnSync('az', ['account', 'get-access-token', '--resource', 'https://management.azure.com/', '--query', 'accessToken', '-o', 'tsv'], { encoding: 'utf8', timeout: 30000 });
  if (result.status !== 0 || !result.stdout.trim()) throw new Error('Unable to obtain an Azure management token.');
  await runAuthenticatedProbe(process.env, result.stdout.trim());
  console.log('Allowed role assignment creation and deletion succeeded; disallowed role and principal writes and deletes were denied.');
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  main().catch((error) => { console.error(error.message); process.exitCode = 1; });
}
