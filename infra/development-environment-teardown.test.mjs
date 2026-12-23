import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { mkdtempSync, mkdirSync, readdirSync, rmdirSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { hash } from './development-terraform-plan.mjs';
import { azureStatus } from './development-terraform-apply.mjs';
import { runTeardown, validateInventory, verifyInventory, waitForEnvironmentDeletion } from './development-environment-teardown.mjs';

const subscription = '11111111-2222-3333-4444-555555555555';
const commit = 'a'.repeat(40);
const root = `/subscriptions/${subscription}/resourceGroups/old/providers/Microsoft.App`;
const legacy = `${root}/managedEnvironments/old`;
const replacement = `/subscriptions/${subscription}/resourceGroups/new/providers/Microsoft.App/managedEnvironments/new`;
const inventory = {
  environmentId: legacy,
  apps: [`${root}/containerApps/api`, `${root}/containerApps/web`],
  jobs: [`${root}/jobs/migration`],
  certificates: [`${legacy}/managedCertificates/web`],
};

function fixture() {
  const base = mkdtempSync(path.join(os.tmpdir(), 'teardown-test-'));
  const temp = path.join(base, 'runner');
  mkdirSync(temp);
  const json = JSON.stringify(inventory);
  return {
    env: {
      ...process.env,
      SOURCE_REPOSITORY: 'example/identity',
      SOURCE_COMMIT: commit,
      WORKFLOW_COMMIT: commit,
      WORKFLOW_TOKEN: 'workflow-token',
      GITHUB_REPOSITORY: 'example/identity',
      GITHUB_WORKSPACE: base,
      GITHUB_RUN_ID: '123',
      GITHUB_RUN_ATTEMPT: '1',
      RUNNER_TEMP: temp,
      GH_TOKEN: 'token',
      ARM_SUBSCRIPTION_ID: subscription,
      DIAGNOSTIC_ACCOUNT: 'diagnostics',
      DIAGNOSTIC_CONTAINER: 'private-diagnostics',
      LEGACY_ENVIRONMENT_ID: legacy,
      EXPECTED_ENVIRONMENT_ID: replacement,
      LEGACY_INVENTORY: json,
      APPROVED_INVENTORY_SHA256: hash(json),
      DNS_RECOVERY_CONFIRMED: 'true',
      INVENTORY_ACCESS_CONFIRMED: 'true',
      TEARDOWN_DEADLINE_UNIX_MS: String(Date.now() + 50 * 60 * 1000),
    },
    temp,
    cleanup() {
      rmdirSync(temp);
      rmdirSync(base);
    },
  };
}

function liveInventory() {
  return [
    inventory.apps.map((id) => ({ id, environmentId: legacy })),
    inventory.jobs.map((id) => ({ id, environmentId: legacy })),
    inventory.certificates.map((id) => ({ id })),
    inventory.certificates.map((id) => ({ id })),
  ];
}

function runnerFor(commands, changedInventory = false) {
  return (command, args) => {
    commands.push([command, ...args]);
    let stdout = '';
    if (command === 'git') stdout = commit;
    if (command === 'gh') {
      const endpoint = args[1];
      stdout = endpoint.endsWith('/deployment-branch-policies')
        ? JSON.stringify({ total_count: 1, branch_policies: [{ name: 'main', type: 'branch' }] })
        : endpoint.endsWith('/environments/development-terraform-apply')
          ? JSON.stringify({
            can_admins_bypass: false,
            protection_rules: [{ type: 'required_reviewers', prevent_self_review: true, reviewers: [{ type: 'User' }] }],
            deployment_branch_policy: { protected_branches: false, custom_branch_policies: true },
          })
          : endpoint.includes('/actions/workflows/')
            ? JSON.stringify({ total_count: 1, workflow_runs: [{ id: 1, run_attempt: 1, head_sha: commit, event: 'push' }] })
            : endpoint.includes('/actions/runs/')
              ? JSON.stringify({
                total_count: 6,
                jobs: [
                  'validate-terraform', 'web', 'build-and-test',
                  'scan-images (api, src/Identity.Api/Dockerfile)',
                  'scan-images (worker, src/Identity.Worker/Dockerfile)',
                  'scan-images (migrate, infra/Dockerfile.migrate)',
                ].map((name) => ({ name, status: 'completed', conclusion: 'success' })),
              })
              : commit;
    }
    if (command === 'az' && args[0] === 'account') stdout = 'private-token';
    if (command === 'az' && args[1] === 'container') stdout = '{"properties":{"publicAccess":null}}';
    if (command === 'az' && args[0] === 'containerapp' && args.includes('list')) {
      const [apps, jobs, certificates] = liveInventory();
      if (changedInventory) apps.push({ id: `${root}/containerApps/unreviewed`, environmentId: legacy });
      stdout = JSON.stringify(args[1] === 'list' ? apps : args[1] === 'job' ? jobs : certificates);
    }
    if (command === 'az' && args[0] === 'resource' && args[1] === 'list') {
      stdout = JSON.stringify(liveInventory()[3]);
    }
    return { status: 0, stdout, stderr: '' };
  };
}

test('requires a bound inventory, DNS recovery, subscription inventory access, and valid exact resource IDs', () => {
  const f = fixture();
  try {
    assert.deepEqual(validateInventory(f.env), inventory);
    for (const change of [
      { DNS_RECOVERY_CONFIRMED: 'false' },
      { INVENTORY_ACCESS_CONFIRMED: 'false' },
      { APPROVED_INVENTORY_SHA256: 'b'.repeat(64) },
      { EXPECTED_ENVIRONMENT_ID: legacy },
    ]) assert.throws(() => validateInventory({ ...f.env, ...change }));
    for (const invalid of [
      { ...inventory, apps: [...inventory.apps, inventory.apps[0]] },
      { ...inventory, apps: [`${root}/containerApps/api/extra`] },
      { ...inventory, certificates: [`${replacement}/managedCertificates/web`] },
      { ...inventory, jobs: [`${root}/managedIdentities/not-a-job`] },
    ]) {
      const json = JSON.stringify(invalid);
      assert.throws(() => validateInventory({ ...f.env, LEGACY_INVENTORY: json, APPROVED_INVENTORY_SHA256: hash(json) }));
    }
  } finally {
    f.cleanup();
  }
});

test('requires an exact live inventory and rejects unknown or malformed workloads', () => {
  const [apps, jobs, certificates, resources] = liveInventory();
  verifyInventory(inventory, apps, jobs, certificates, resources);
  verifyInventory(inventory, apps.map(({ id }) => ({ id, managedEnvironmentId: legacy })), jobs, certificates, resources);
  assert.throws(() => verifyInventory(inventory, [...apps, { id: `${root}/containerApps/extra`, environmentId: legacy }], jobs, certificates, resources));
  assert.throws(() => verifyInventory(inventory, apps, [{ id: inventory.jobs[0] }], certificates, resources));
  assert.throws(() => verifyInventory(inventory, [{ ...apps[0], managedEnvironmentId: replacement }, apps[1]], jobs, certificates, resources));
  assert.throws(() => verifyInventory(inventory, apps, jobs, [], resources));
  assert.throws(() => verifyInventory(inventory, apps, jobs, certificates, [...resources, { id: `${legacy}/storages/unreviewed` }]));
});

test('waits for asynchronous deletion and rejects unverifiable or overdue deletion', async () => {
  let checks = 0;
  let delays = 0;
  await waitForEnvironmentDeletion(legacy, 'token', async () => ++checks === 3 ? 404 : 200, 90_000,
    async () => { delays++; }, () => 0);
  assert.equal(delays, 2);
  await assert.rejects(() => waitForEnvironmentDeletion(legacy, 'token', async () => 403, 90_000, async () => {}, () => 0));
  let time = 0;
  await assert.rejects(() => waitForEnvironmentDeletion(legacy, 'token', async () => 200, 60_000,
    async (ms) => { time += ms; }, () => time));
});

test('bounds Azure status requests and rejects interrupted responses', async () => {
  const fakeRequest = (event) => (_url, _options, callback) => {
    const req = new EventEmitter();
    req.destroy = () => req.emit('error', new Error('interrupted'));
    req.end = () => {
      if (event === 'timeout') return;
      queueMicrotask(() => {
        const res = new EventEmitter();
        res.statusCode = 404;
        res.complete = event === 'end';
        res.resume = () => {};
        callback(res);
        res.emit(event);
      });
    };
    return req;
  };
  assert.equal(await azureStatus(legacy, 'token', 100, fakeRequest('end')), 404);
  for (const event of ['aborted', 'close', 'timeout']) {
    await assert.rejects(() => azureStatus(legacy, 'token', 5, fakeRequest(event)));
  }
});

test('reserves time for a private diagnostic when preflight uses the deadline', async () => {
  const f = fixture();
  const commands = [];
  const baseRunner = runnerFor(commands);
  const original = console.error;
  let time = 0;
  f.env.TEARDOWN_DEADLINE_UNIX_MS = '1000';
  console.error = () => {};
  try {
    await runTeardown(f.env, (command, args, options) => {
      const result = baseRunner(command, args, options);
      if (args.includes('teardown/123-1-preflight.txt')) time = 1000;
      return result;
    }, async (id) => id === legacy ? 200 : 404, async () => {}, () => time);
    assert.equal(commands.filter((args) => args[0] === 'az' && args.includes('delete')).length, 0);
    assert.ok(commands.some((args) => args.includes('teardown/123-1-failure.txt')));
    assert.equal(process.exitCode, 1);
  } finally {
    process.exitCode = 0;
    console.error = original;
    f.cleanup();
  }
});

test('rejects invalid deadlines without creating temporary files', async () => {
  const f = fixture();
  try {
    for (const deadline of ['invalid', String(Date.now() + 60 * 60 * 1000)]) {
      await assert.rejects(() => runTeardown({ ...f.env, TEARDOWN_DEADLINE_UNIX_MS: deadline }));
      assert.deepEqual(readdirSync(f.temp), []);
    }
  } finally {
    f.cleanup();
  }
});

test('deletes only reviewed resources after protected checks and a private preflight', async () => {
  const f = fixture();
  const commands = [];
  let legacyChecks = 0;
  const original = console.log;
  const messages = [];
  console.log = (message) => messages.push(message);
  try {
    await runTeardown(f.env, runnerFor(commands), async (id, token) => {
      assert.equal(token, 'private-token');
      if (id === replacement) return 404;
      return ++legacyChecks <= 2 ? 200 : 404;
    });
    const deletes = commands.filter(([command, ...args]) => command === 'az' && args.includes('delete'));
    assert.deepEqual(deletes.map((args) => args[args.indexOf(args.includes('--certificate') ? '--certificate' : '--ids') + 1]),
      [...inventory.apps, ...inventory.jobs, ...inventory.certificates, legacy]);
    assert.ok(deletes.at(-1).includes('--no-wait'));
    const preflight = commands.findIndex((args) => args.includes('upload'));
    assert.ok(preflight >= 0 && preflight < commands.indexOf(deletes[0]));
    assert.doesNotMatch(messages.join('\n'), /private-token|subscriptions/);
    assert.deepEqual(readdirSync(f.temp), []);
  } finally {
    console.log = original;
    f.cleanup();
  }
});

for (const [description, changedInventory, status] of [
  ['inventory changes', true, async (id) => id === legacy ? 200 : 404],
  ['the replacement already exists', false, async () => 200],
  ['legacy access is denied', false, async () => 403],
]) {
  test(`never deletes when ${description}`, async () => {
    const f = fixture();
    const commands = [];
    const original = console.error;
    console.error = () => {};
    try {
      await runTeardown(f.env, runnerFor(commands, changedInventory), status);
      assert.equal(commands.filter((args) => args[0] === 'az' && args.includes('delete')).length, 0);
      assert.equal(process.exitCode, 1);
      assert.deepEqual(readdirSync(f.temp), []);
    } finally {
      process.exitCode = 0;
      console.error = original;
      f.cleanup();
    }
  });
}

test('stops after a deletion error and records a private failure', async () => {
  const f = fixture();
  const commands = [];
  const runner = runnerFor(commands);
  const original = console.error;
  console.error = () => {};
  try {
    await runTeardown(f.env, (command, args, options) => {
      if (command === 'az' && args[0] === 'containerapp' && args[1] === 'delete') {
        commands.push([command, ...args]);
        return { status: 1, stdout: '', stderr: 'private Azure failure' };
      }
      return runner(command, args, options);
    }, async (id) => id === legacy ? 200 : 404);
    assert.equal(commands.filter((args) => args[0] === 'az' && args.includes('delete')).length, 1);
    assert.ok(commands.some((args) => args.includes('teardown/123-1-failure.txt')));
    assert.equal(process.exitCode, 1);
    assert.deepEqual(readdirSync(f.temp), []);
  } finally {
    process.exitCode = 0;
    console.error = original;
    f.cleanup();
  }
});
