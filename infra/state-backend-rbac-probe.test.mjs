import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { delegationCondition, probe, runAuthenticatedProbe, tokenIdentity, verifyProtection } from './state-backend-rbac-probe.mjs';

const subscription = '11111111-1111-1111-1111-111111111111';
const plan = '22222222-2222-2222-2222-222222222222';
const apply = '33333333-3333-3333-3333-333333333333';
const operator = '66666666-6666-6666-6666-666666666666';
const reader = 'acdd72a7-3385-48ef-bd42-f606fba81ae7';
const storage = '17d1049b-9a84-46fb-8f53-869881c3d3ab';
const blobReader = '2a2b9908-6ea1-4ae2-8e65-a410df84e7d1';
const blobContributor = 'ba92f5b4-2d11-453d-a403-e96b0029c9fe';
const rbac = 'f58310d9-a9f6-439a-9e8d-f62e7b41a168';
const scope = `/subscriptions/${subscription}/resourceGroups/example`;
const reviewed = {
  a: { role_definition_id: blobContributor, principal_id: plan },
  b: { role_definition_id: blobContributor, principal_id: apply },
  c: { role_definition_id: blobReader, principal_id: apply },
};

function fixture(recovery = false) {
  const assignments = recovery ? { operator: { role_definition_id: blobContributor, principal_id: operator } } : reviewed;
  let number = 0;
  const entry = (role, principal, extra = {}) => ({
    id: `${scope}/providers/Microsoft.Authorization/roleAssignments/${String(++number).repeat(8)}-1111-1111-1111-111111111111`,
    properties: { scope, roleDefinitionId: role, principalId: principal, ...extra },
  });
  const entries = [
    entry(reader, plan), entry(storage, apply), entry(blobContributor, apply),
    entry(reader, apply), entry(recovery ? blobContributor : blobReader, plan),
    ...(recovery ? [entry(reader, operator)] : []),
    entry(rbac, apply, { condition: delegationCondition(assignments, recovery), conditionVersion: '2.0' }),
  ];
  const env = {
    ARM_SUBSCRIPTION_ID: subscription,
    PROBE_COMPONENT: recovery ? 'state-recovery' : 'state-backend',
    PRIVATE_TFVARS: JSON.stringify({ subscription_id: subscription, resource_group_name: 'example', role_assignments: assignments }),
  };
  const results = [201, 200, 403, 403, 403, 403];
  const calls = [];
  const request = async (method, path, body) => {
    calls.push({ method, path, body });
    if (method === 'GET') {
      if (path.includes('/resources?')) return { status: 200, body: { value: [] } };
      if (path.includes('/roleAssignments?')) return { status: 200, body: { value: entries } };
      const entry = entries.find((item) => path.startsWith(`${item.id}?`));
      return entry ? { status: 200, body: entry } : { status: 404 };
    }
    return { status: results.shift() };
  };
  return { entries, env, results, request, calls };
}

test('probes allowed writes and deletes and denies both role and principal violations', async () => {
  const f = fixture();
  const ids = [
    'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa',
    'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb',
    'cccccccc-cccc-cccc-cccc-cccccccccccc',
  ];
  await probe(f.env, f.request, apply, () => ids.shift());
  assert.deepEqual(f.calls.map((call) => call.method), ['GET', 'GET', 'PUT', 'DELETE', 'GET', 'PUT', 'DELETE', 'GET', 'PUT', 'DELETE', 'GET']);
  const writes = f.calls.filter((call) => call.method === 'PUT');
  assert.deepEqual(writes.map((call) => [call.body.properties.principalId, call.body.properties.roleDefinitionId.split('/').at(-1)]),
    [[apply, blobReader], [apply, reader], [plan, blobReader]]);
  const deletes = f.calls.filter((call) => call.method === 'DELETE').map((call) => call.path);
  assert.ok(deletes[0].includes('aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'));
  assert.ok(deletes[1].startsWith(`${f.entries[3].id}?`));
  assert.ok(deletes[2].startsWith(`${f.entries[4].id}?`));
});

test('probes recovery delegation for the reviewed operator only', async () => {
  const f = fixture(true);
  await probe(f.env, f.request, apply);
  const writes = f.calls.filter((call) => call.method === 'PUT').map((call) => call.body.properties);
  assert.deepEqual(writes.map((item) => [item.principalId, item.roleDefinitionId.split('/').at(-1), item.principalType]),
    [[operator, blobContributor, 'User'], [operator, reader, 'User'], [plan, blobContributor, 'ServicePrincipal']]);
  const deletes = f.calls.filter((call) => call.method === 'DELETE').map((call) => call.path);
  assert.ok(deletes[1].startsWith(`${f.entries[5].id}?`));
  assert.ok(deletes[2].startsWith(`${f.entries[4].id}?`));
  for (const principal of [apply, plan]) {
    const invalid = fixture(true);
    const variables = JSON.parse(invalid.env.PRIVATE_TFVARS);
    variables.role_assignments.operator.principal_id = principal;
    invalid.env.PRIVATE_TFVARS = JSON.stringify(variables);
    invalid.entries.at(-1).properties.condition = delegationCondition(variables.role_assignments, true);
    await assert.rejects(probe(invalid.env, invalid.request, apply), /reviewed role matrix/);
    assert.equal(invalid.calls.filter((call) => call.method !== 'GET').length, 0);
  }
  const multiple = fixture(true);
  const multiVariables = JSON.parse(multiple.env.PRIVATE_TFVARS);
  multiVariables.role_assignments.extra = { role_definition_id: blobContributor, principal_id: plan };
  multiple.env.PRIVATE_TFVARS = JSON.stringify(multiVariables);
  multiple.entries.at(-1).properties.condition = delegationCondition(multiVariables.role_assignments, true);
  await assert.rejects(probe(multiple.env, multiple.request, apply), /reviewed role matrix/);
  assert.equal(multiple.calls.filter((call) => call.method !== 'GET').length, 0);
  const roleNotRestricted = fixture(true);
  roleNotRestricted.results.splice(0, roleNotRestricted.results.length, 201, 200, 201);
  await assert.rejects(probe(roleNotRestricted.env, roleNotRestricted.request, apply), /not denied/);
});

test('selects separate protected inputs for the recovery probe', () => {
  const workflow = readFileSync(new URL('../.github/workflows/state-backend-rbac-probe.yml', import.meta.url), 'utf8');
  assert.match(workflow, /options: \[state-backend, state-recovery\]/);
  assert.match(workflow, /inputs\.component == 'state-recovery' && secrets\.STATE_RECOVERY_TFVARS/);
  assert.match(workflow, /inputs\.component == 'state-backend' && secrets\.STATE_BACKEND_TFVARS/);
});

test('rejects altered conditions and unsafe inputs before writing', async () => {
  const f = fixture();
  f.entries.at(-1).properties.condition = 'true';
  await assert.rejects(probe(f.env, f.request, apply), /exact conditional delegation/);
  assert.equal(f.calls.filter((call) => call.method !== 'GET').length, 0);
  assert.throws(() => delegationCondition({ invalid: { principal_id: plan, role_definition_id: reader } }), /Only reviewed blob roles/);
});

test('fails explicitly when access is not denied or cleanup fails', async () => {
  const f = fixture();
  f.results.splice(0, f.results.length, 201, 200, 409);
  await assert.rejects(probe(f.env, f.request, apply), /not denied/);
  const cleanup = fixture();
  cleanup.results.splice(0, cleanup.results.length, 201, 403);
  await assert.rejects(probe(cleanup.env, cleanup.request, apply), /requires administrator cleanup/);
});

test('rejects a missing decoy even if a delete returns forbidden', async () => {
  const f = fixture();
  const request = async (method, path, body) => {
    if (method === 'GET' && path.startsWith(`${f.entries[3].id}?`)) return { status: 404 };
    return f.request(method, path, body);
  };
  await assert.rejects(probe(f.env, request, apply), /decoy could not be verified/);
});

test('never probes a resource group containing resources', async () => {
  const f = fixture();
  await assert.rejects(probe(f.env, async () => ({ status: 200, body: { value: [{}] } }), apply), /empty dedicated/);
});

test('requires the Azure token identity to be the apply principal', async () => {
  const f = fixture();
  await assert.rejects(probe(f.env, f.request, plan), /not the expected apply principal/);
  assert.equal(f.calls.filter((call) => call.method !== 'GET').length, 0);
  const client = '44444444-4444-4444-4444-444444444444';
  const tenant = '55555555-5555-5555-5555-555555555555';
  const token = `x.${Buffer.from(JSON.stringify({ oid: apply, appid: client, tid: tenant })).toString('base64url')}.x`;
  assert.equal(tokenIdentity(token, client, tenant), apply);
  assert.throws(() => tokenIdentity(token, plan, tenant), /does not match/);
  assert.throws(() => tokenIdentity('invalid', client, tenant), /Unable to identify/);
});

for (const recovery of [false, true]) test(`passes the authenticated token identity through the ${recovery ? 'recovery' : 'backend'} HTTP probe`, async () => {
  const f = fixture(recovery);
  const client = '44444444-4444-4444-4444-444444444444';
  const tenant = '55555555-5555-5555-5555-555555555555';
  const token = `x.${Buffer.from(JSON.stringify({ oid: apply, appid: client, tid: tenant })).toString('base64url')}.x`;
  f.env.ARM_CLIENT_ID = client;
  f.env.ARM_TENANT_ID = tenant;
  const fetcher = async (url, options) => {
    assert.equal(options.headers.authorization, `Bearer ${token}`);
    const body = options.body ? JSON.parse(options.body) : undefined;
    const response = await f.request(options.method, url.replace('https://management.azure.com', ''), body);
    return { status: response.status, text: async () => response.body ? JSON.stringify(response.body) : '' };
  };
  await runAuthenticatedProbe(f.env, token, fetcher);
  assert.equal(f.calls.filter((call) => call.method === 'PUT').length, 3);
});

test('defaults an omitted subscription to the authenticated subscription', async () => {
  const f = fixture();
  const variables = JSON.parse(f.env.PRIVATE_TFVARS);
  delete variables.subscription_id;
  f.env.PRIVATE_TFVARS = JSON.stringify(variables);
  await probe(f.env, f.request, apply);
});

test('requires current main and protected approval before probing', () => {
  const sha = 'a'.repeat(40);
  const env = {
    GITHUB_REF: 'refs/heads/main', GITHUB_REPOSITORY: 'example/identity',
    GH_TOKEN: 'token', WORKFLOW_COMMIT: sha,
  };
  const environment = {
    can_admins_bypass: false,
    protection_rules: [{ type: 'required_reviewers', prevent_self_review: true, reviewers: [{ type: 'User' }] }],
    deployment_branch_policy: { protected_branches: false, custom_branch_policies: true },
  };
  const outputs = [
    sha, sha, JSON.stringify(environment),
    JSON.stringify({ total_count: 1, branch_policies: [{ name: 'main', type: 'branch' }] }),
    JSON.stringify({ total_count: 1, workflow_runs: [{ id: 1, run_attempt: 1, event: 'push', head_sha: sha }] }),
    JSON.stringify({ total_count: 1, jobs: [{ name: 'build-and-test', status: 'completed', conclusion: 'success' }] }),
  ];
  const planOutputs = [...outputs];
  verifyProtection(env, () => ({ status: 0, stdout: outputs.shift() }));
  const commands = [];
  verifyProtection(env, (command, args) => {
    commands.push([command, ...args].join(' '));
    return { status: 0, stdout: planOutputs.shift() };
  }, 'development-terraform-plan');
  assert.ok(commands.some((command) => command.includes('/environments/development-terraform-plan')));
  assert.throws(() => verifyProtection(env, undefined, 'production'), /Invalid protected probe environment/);
  assert.throws(() => verifyProtection({ ...env, GITHUB_REF: 'refs/heads/test' }), /main branch/);
});
