import assert from 'node:assert/strict';
import test from 'node:test';
import { probeConfiguration, probeDataAccess } from './state-backend-data-probe.mjs';

const subscription = '11111111-1111-1111-1111-111111111111';
const plan = '22222222-2222-2222-2222-222222222222';
const apply = '33333333-3333-3333-3333-333333333333';
const contributor = 'ba92f5b4-2d11-453d-a403-e96b0029c9fe';
const reader = '2a2b9908-6ea1-4ae2-8e65-a410df84e7d1';
const id = '44444444-4444-4444-4444-444444444444';

function fixture(identity) {
  const role = (principal, container, definition) => ({
    principal_id: principal, container, role_definition_id: `/subscriptions/${subscription}/providers/Microsoft.Authorization/roleDefinitions/${definition}`,
  });
  const variables = {
    subscription_id: subscription,
    storage_account_name: 'examplestate001',
    containers: ['state-container', 'plan-container', 'diag-container'],
    role_assignments: {
      ps: role(plan, 'state-container', contributor),
      pp: role(plan, 'plan-container', contributor),
      as: role(apply, 'state-container', contributor),
      ap: role(apply, 'plan-container', reader),
      ad: role(apply, 'diag-container', contributor),
    },
  };
  const env = {
    PROBE_IDENTITY: identity, ARM_SUBSCRIPTION_ID: subscription,
    STATE_CONTAINER: 'state-container', PLAN_CONTAINER: 'plan-container',
    PRIVATE_TFVARS: JSON.stringify(variables), GITHUB_RUN_ID: '123', GITHUB_RUN_ATTEMPT: '1',
    VERIFY_BACKEND_CONFIGURATION: 'false',
  };
  const principal = identity === 'plan' ? plan : apply;
  const calls = [];
  const request = async (method, url) => {
    const container = new URL(url).pathname.split('/')[1];
    calls.push({ method, container, url });
    const role = Object.values(variables.role_assignments).find((entry) => entry.principal_id === principal && entry.container === container);
    if (method === 'GET' && url.includes('?restype=container')) return { status: role ? 200 : 403 };
    if (method === 'GET' && url.includes('data-access-canary-')) return { status: 200, body: 'non-sensitive shared access probe' };
    if (method === 'DELETE' && url.includes('data-access-canary-')) return { status: 403 };
    if (method === 'PUT') return {
      status: role?.role_definition_id.endsWith(contributor) ? 201 : 403,
      headers: new Headers({ 'x-ms-version-id': 'example-version' }),
    };
    if (method === 'GET') return { status: 200, body: 'non-sensitive access probe' };
    if (method === 'DELETE') return { status: 202 };
    throw new Error('Unexpected request');
  };
  return { env, principal, variables, request, calls };
}

for (const identity of ['plan', 'apply']) test(`verifies and cleans disposable ${identity} writes and denied operations`, async () => {
  const f = fixture(identity);
  await probeDataAccess(f.env, f.principal, f.request, () => id);
  assert.equal(f.calls.filter((call) => call.method === 'DELETE').length, identity === 'plan' ? 2 : 3);
  if (identity === 'plan') {
    assert.equal(f.calls.filter((call) => call.container === 'diag-container').length, 2);
  } else {
    assert.equal(f.calls.filter((call) => call.container === 'plan-container' && call.method === 'PUT').length, 1);
    assert.equal(f.calls.filter((call) => call.container === 'plan-container' && call.method === 'DELETE').length, 1);
  }
});

test('rejects mismatched identities and unsafe replacement configuration before access', () => {
  const f = fixture('plan');
  assert.throws(() => probeConfiguration(f.env, apply), /role matrix/);
  f.variables.storage_account_name = 'bad.example';
  f.env.PRIVATE_TFVARS = JSON.stringify(f.variables);
  assert.throws(() => probeConfiguration(f.env, plan), /configuration/);
});

test('requires every active backend account and diagnostic container to match when requested', () => {
  for (const identity of ['plan', 'apply']) {
    const f = fixture(identity);
    Object.assign(f.env, {
      VERIFY_BACKEND_CONFIGURATION: 'true', STATE_ACCOUNT: 'examplestate001', PLAN_ACCOUNT: 'examplestate001',
      DIAGNOSTIC_ACCOUNT: 'examplestate001', DIAGNOSTIC_CONTAINER: 'diag-container',
    });
    probeConfiguration(f.env, f.principal);
    for (const key of identity === 'plan' ? ['STATE_ACCOUNT', 'PLAN_ACCOUNT'] :
      ['STATE_ACCOUNT', 'PLAN_ACCOUNT', 'DIAGNOSTIC_ACCOUNT', 'DIAGNOSTIC_CONTAINER']) {
      const bad = { ...f.env, [key]: 'incorrect' };
      assert.throws(() => probeConfiguration(bad, f.principal), /does not match/);
    }
    assert.throws(() => probeConfiguration({ ...f.env, VERIFY_BACKEND_CONFIGURATION: 'invalid' }, f.principal), /verification mode/);
  }
});

test('removes unexpected write access before reporting it', async () => {
  const f = fixture('apply');
  const request = async (method, url, ...args) => {
    if (method === 'PUT' && url.includes('/plan-container/')) {
      return { status: 201, headers: new Headers({ 'x-ms-version-id': 'example-version' }) };
    }
    return f.request(method, url, ...args);
  };
  await assert.rejects(probeDataAccess(f.env, f.principal, request, () => id), /Unexpected write access/);
  assert.equal(f.calls.filter((call) => call.container === 'plan-container' && call.method === 'DELETE').length, 2);
});

test('reports uncertain creation without suppressing cleanup details', async () => {
  const f = fixture('plan');
  const request = async (method, url, ...args) => {
    if (method === 'PUT') throw new Error('connection lost');
    return f.request(method, url, ...args);
  };
  await assert.rejects(probeDataAccess(f.env, f.principal, request, () => id), /Unknown creation result.*data-access-probe/);
});

test('rejects unexpected access to the diagnostic container', async () => {
  const f = fixture('plan');
  const request = async (method, url, ...args) => {
    if (method === 'GET' && url.includes('/diag-container?')) return { status: 200 };
    return f.request(method, url, ...args);
  };
  await assert.rejects(probeDataAccess(f.env, f.principal, request, () => id), /Unexpected list access/);
});

test('removes the current blob and reports missing version metadata', async () => {
  const f = fixture('plan');
  const request = async (method, url, ...args) => {
    const response = await f.request(method, url, ...args);
    if (method === 'PUT') response.headers = new Headers();
    return response;
  };
  await assert.rejects(probeDataAccess(f.env, f.principal, request, () => id), /Version cleanup requires inspection/);
  assert.equal(f.calls.filter((call) => call.method === 'DELETE').length, 1);
});

test('rejects write-only diagnostic access even when listing is denied', async () => {
  const f = fixture('plan');
  const request = async (method, url, ...args) => {
    if (url.includes('/diag-container/') && method === 'PUT') {
      return { status: 201, headers: new Headers({ 'x-ms-version-id': 'example-version' }) };
    }
    if (url.includes('/diag-container/') && ['GET', 'DELETE'].includes(method)) return { status: 403 };
    return f.request(method, url, ...args);
  };
  await assert.rejects(probeDataAccess(f.env, f.principal, request, () => id), /Cleanup required for diag-container/);
});

test('requires apply to read, but not delete, the shared plan canary', async () => {
  const f = fixture('apply');
  await assert.rejects(probeDataAccess(f.env, f.principal, async (method, url, ...args) => {
    if (method === 'GET' && url.includes('data-access-canary-')) return { status: 403 };
    return f.request(method, url, ...args);
  }, () => id), /cannot read the plan canary/);
  await assert.rejects(probeDataAccess(f.env, f.principal, async (method, url, ...args) => {
    if (method === 'DELETE' && url.includes('data-access-canary-')) return { status: 202 };
    return f.request(method, url, ...args);
  }, () => id), /Unexpected plan canary delete result/);
});
