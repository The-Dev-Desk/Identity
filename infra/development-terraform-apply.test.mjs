import assert from 'node:assert/strict';
import { mkdtempSync, mkdirSync, readFileSync, readdirSync, rmdirSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { hash, prepareInputs, selectPrivateInputs, validateEnvironmentInputs } from './development-terraform-plan.mjs';
import { runApply, validateBinding, validatePlanChanges, verifyNoOverlap } from './development-terraform-apply.mjs';

const subscription = '11111111-2222-3333-4444-555555555555';
const commit = 'a'.repeat(40);
const legacy = `/subscriptions/${subscription}/resourceGroups/old/providers/Microsoft.App/managedEnvironments/old`;
const replacement = `/subscriptions/${subscription}/resourceGroups/new/providers/Microsoft.App/managedEnvironments/new`;
const environment = {
  can_admins_bypass: false,
  protection_rules: [{ type: 'required_reviewers', prevent_self_review: true, reviewers: [{ type: 'User' }] }],
  deployment_branch_policy: { protected_branches: false, custom_branch_policies: true },
};
const requiredJobs = [
  'validate-terraform', 'web', 'build-and-test',
  'scan-images (api, src/Identity.Api/Dockerfile)',
  'scan-images (worker, src/Identity.Worker/Dockerfile)',
  'scan-images (migrate, infra/Dockerfile.migrate)',
];

function fixture() {
  const base = mkdtempSync(path.join(os.tmpdir(), 'identity-apply-test-'));
  const source = path.join(base, 'terraform-source');
  const infra = path.join(source, 'infra');
  const root = path.join(infra, 'terraform');
  const temp = path.join(base, 'runner');
  mkdirSync(root, { recursive: true });
  mkdirSync(temp);
  const lock = path.join(root, '.terraform.lock.hcl');
  writeFileSync(lock, 'test lock');
  const env = {
    ...process.env,
    COMPONENT: 'identity',
    CAPACITY_MODE: 'testing',
    SOURCE_REPOSITORY: 'example/identity',
    SOURCE_COMMIT: commit,
    WORKFLOW_COMMIT: commit,
    WORKFLOW_TOKEN: 'workflow-token',
    GITHUB_REPOSITORY: 'example/identity',
    GITHUB_WORKSPACE: base,
    GITHUB_RUN_ID: '456',
    GITHUB_RUN_ATTEMPT: '1',
    RUNNER_TEMP: temp,
    GH_TOKEN: 'source-token',
    ARM_CLIENT_ID: 'client',
    ARM_TENANT_ID: 'tenant',
    ARM_SUBSCRIPTION_ID: subscription,
    STATE_ACCOUNT: 'state',
    STATE_CONTAINER: 'state-container',
    STATE_KEY: 'identity.tfstate',
    PLAN_ACCOUNT: 'plans',
    PLAN_CONTAINER: 'private-plans',
    DIAGNOSTIC_ACCOUNT: 'diagnostics',
    DIAGNOSTIC_CONTAINER: 'private-diagnostics',
    LEGACY_ENVIRONMENT_ID: legacy,
    EXPECTED_ENVIRONMENT_ID: replacement,
    PRIVATE_TFVARS: JSON.stringify({ external_container_apps_environment_id: replacement }),
    PRIVATE_IMPORTS: '[]',
    APPROVED_PLAN_RUN: '123-1',
  };
  const prepared = prepareInputs(env.COMPONENT, subscription, env.PRIVATE_TFVARS, env.PRIVATE_IMPORTS, env.CAPACITY_MODE);
  const plan = Buffer.from('saved-plan');
  const text = Buffer.from('private-plan-text');
  const metadata = {
    component: env.COMPONENT,
    sourceRepository: env.SOURCE_REPOSITORY,
    sourceCommit: env.SOURCE_COMMIT,
    workflowCommit: env.WORKFLOW_COMMIT,
    planSha256: hash(plan),
    textSha256: hash(text),
    variablesSha256: hash(JSON.stringify(prepared.variables)),
    importsSha256: hash(JSON.stringify(prepared.imports)),
    backendSha256: hash(JSON.stringify([subscription, env.STATE_ACCOUNT, env.STATE_CONTAINER, env.STATE_KEY])),
    lockSha256: hash(readFileSync(lock)),
    legacyEnvironmentId: legacy,
    expectedEnvironmentId: replacement,
  };
  const contents = { plan, text, metadata: Buffer.from(JSON.stringify(metadata)) };
  env.APPROVED_PLAN_SHA256 = metadata.planSha256;
  env.APPROVED_METADATA_SHA256 = hash(contents.metadata);
  return {
    env, prepared, metadata, contents, lock, temp, root,
    cleanup() {
      rmSync(lock);
      rmdirSync(root);
      rmdirSync(infra);
      rmdirSync(source);
      rmdirSync(temp);
      rmdirSync(base);
    },
  };
}

test('binds a recent plan to reviewed metadata, inputs, source, and backend', () => {
  const f = fixture();
  try {
    const now = Date.now();
    const created = new Date(now - 1000).toISOString();
    validateBinding(f.env, f.metadata, f.contents, f.prepared, readFileSync(f.lock), created, now);
    assert.throws(() => validateBinding({ ...f.env, STATE_KEY: 'other' }, f.metadata, f.contents, f.prepared, readFileSync(f.lock), created, now));
    assert.throws(() => validateBinding({ ...f.env, WORKFLOW_COMMIT: 'b'.repeat(40) }, f.metadata, f.contents, f.prepared, readFileSync(f.lock), created, now));
    assert.throws(() => validateBinding(f.env, f.metadata, { ...f.contents, plan: Buffer.from('tampered') }, f.prepared, readFileSync(f.lock), created, now));
    assert.throws(() => validateBinding(f.env, f.metadata, { ...f.contents, text: Buffer.from('tampered') }, f.prepared, readFileSync(f.lock), created, now));
    assert.throws(() => validateBinding(f.env, f.metadata, { ...f.contents, metadata: Buffer.from('{}') }, f.prepared, readFileSync(f.lock), created, now));
    assert.throws(() => validateBinding(f.env, f.metadata, f.contents, f.prepared, readFileSync(f.lock), new Date(now - 86_400_001).toISOString(), now));
    assert.throws(() => validateBinding({ ...f.env, LEGACY_ENVIRONMENT_ID: replacement }, f.metadata, f.contents, f.prepared, readFileSync(f.lock), created, now));
    const idle = prepareInputs('identity', subscription, f.env.PRIVATE_TFVARS, f.env.PRIVATE_IMPORTS, 'idle');
    assert.throws(() => validateBinding(f.env, f.metadata, f.contents, idle, readFileSync(f.lock), created, now));
    const stagedEnv = { ...f.env, IDENTITY_INPUT_PROFILE: 'staged', IDENTITY_STAGED_TFVARS: '{"different":true}', IDENTITY_STAGED_IMPORTS: '[]' };
    const [variables, imports] = selectPrivateInputs(stagedEnv);
    const staged = prepareInputs('identity', subscription, variables, imports, 'testing');
    assert.throws(() => validateBinding(stagedEnv, f.metadata, f.contents, staged, readFileSync(f.lock), created, now));
  } finally {
    f.cleanup();
  }
});

test('binds Identity migration inputs to the reviewed plan and rejects changes', () => {
  const f = fixture();
  try {
    const env = {
      ...f.env,
      IDENTITY_INPUT_PROFILE: 'migration',
      IDENTITY_MIGRATION_TFVARS: f.env.PRIVATE_TFVARS,
      IDENTITY_MIGRATION_IMPORTS: f.env.PRIVATE_IMPORTS,
    };
    const [variables, imports] = selectPrivateInputs(env);
    const prepared = prepareInputs('identity', subscription, variables, imports, 'testing');
    const created = new Date().toISOString();
    validateBinding(env, f.metadata, f.contents, prepared, readFileSync(f.lock), created, Date.now());
    const changed = prepareInputs('identity', subscription, '{"different":true}', imports, 'testing');
    assert.throws(() => validateBinding(env, f.metadata, f.contents, changed, readFileSync(f.lock), created, Date.now()));
  } finally {
    f.cleanup();
  }
});

test('binds Billing staged inputs to the reviewed plan and rejects changes', () => {
  const f = fixture();
  try {
    const stagedEnv = {
      ...f.env,
      COMPONENT: 'billing',
      CAPACITY_MODE: 'not-applicable',
      BILLING_INPUT_PROFILE: 'staged',
      BILLING_STAGED_TFVARS: JSON.stringify({ container_app_environment_id: replacement }),
      BILLING_STAGED_IMPORTS: '[]',
    };
    const [variables, imports] = selectPrivateInputs(stagedEnv);
    const prepared = prepareInputs('billing', subscription, variables, imports, 'not-applicable');
    const metadata = {
      ...f.metadata,
      component: 'billing',
      variablesSha256: hash(JSON.stringify(prepared.variables)),
      importsSha256: hash(JSON.stringify(prepared.imports)),
    };
    const contents = { ...f.contents, metadata: Buffer.from(JSON.stringify(metadata)) };
    stagedEnv.APPROVED_METADATA_SHA256 = hash(contents.metadata);
    const created = new Date().toISOString();
    validateBinding(stagedEnv, metadata, contents, prepared, readFileSync(f.lock), created, Date.now());
    const changed = prepareInputs('billing', subscription, '{"different":true}', imports, 'not-applicable');
    assert.throws(() => validateBinding(stagedEnv, metadata, contents, changed, readFileSync(f.lock), created, Date.now()));
  } finally {
    f.cleanup();
  }
});

test('rejects applying a Billing migration plan with different staged inputs', () => {
  const f = fixture();
  try {
    const env = {
      ...f.env,
      COMPONENT: 'billing',
      CAPACITY_MODE: 'not-applicable',
      BILLING_INPUT_PROFILE: 'migration',
      BILLING_MIGRATION_TFVARS: JSON.stringify({ container_app_environment_id: replacement }),
      BILLING_MIGRATION_IMPORTS: '[]',
    };
    const [variables, imports] = selectPrivateInputs(env);
    const prepared = prepareInputs('billing', subscription, variables, imports, 'not-applicable');
    const metadata = {
      ...f.metadata,
      component: 'billing',
      variablesSha256: hash(JSON.stringify(prepared.variables)),
      importsSha256: hash(JSON.stringify(prepared.imports)),
    };
    const contents = { ...f.contents, metadata: Buffer.from(JSON.stringify(metadata)) };
    env.APPROVED_METADATA_SHA256 = hash(contents.metadata);
    const created = new Date().toISOString();
    validateBinding(env, metadata, contents, prepared, readFileSync(f.lock), created, Date.now());
    const changed = prepareInputs('billing', subscription, '{"different":true}', imports, 'not-applicable');
    assert.throws(() => validateBinding(env, metadata, contents, changed, readFileSync(f.lock), created, Date.now()));
  } finally {
    f.cleanup();
  }
});

test('rejects foundation deletion and mismatched or overlapping environments', () => {
  validatePlanChanges({ resource_changes: [{ type: 'azurerm_container_app', change: { actions: ['delete', 'create'] } }] });
  for (const resource of [
    { type: 'azurerm_resource_group', change: { actions: ['delete'] } },
    { type: 'azurerm_key_vault', change: { actions: ['delete'] } },
    { type: 'azurerm_mssql_server', change: { actions: ['delete'] } },
    { type: 'azurerm_mssql_database', change: { actions: ['delete'] } },
    { type: 'azurerm_mssql_database', change: { actions: ['forget'] } },
    { type: 'azurerm_virtual_network', change: { actions: ['delete'] } },
    { type: 'azapi_resource', change: { actions: ['delete'], before: { type: 'Microsoft.Sql/servers/databases@2025-01-01' } } },
    { type: 'azapi_resource', change: { actions: ['delete'], before: { type: 'Microsoft.KeyVault/vaults@2023-07-01' } } },
    { type: 'azapi_resource', change: { actions: ['delete'], before: { type: 'Microsoft.OperationalInsights/workspaces@2023-09-01' } } },
    { type: 'azapi_resource', change: { actions: ['delete'] } },
  ]) {
    assert.throws(() => validatePlanChanges({ resource_changes: [resource] }));
  }
  const env = { COMPONENT: 'identity', ARM_SUBSCRIPTION_ID: subscription, LEGACY_ENVIRONMENT_ID: legacy, EXPECTED_ENVIRONMENT_ID: replacement };
  validateEnvironmentInputs(env, { external_container_apps_environment_id: replacement });
  assert.throws(() => validateEnvironmentInputs(env, { external_container_apps_environment_id: legacy }));
  assert.throws(() => validateEnvironmentInputs({ ...env, LEGACY_ENVIRONMENT_ID: replacement }, { external_container_apps_environment_id: replacement }));
  validateEnvironmentInputs({ ...env, COMPONENT: 'foundation' }, {});
  assert.throws(() => validateEnvironmentInputs({ ...env, COMPONENT: 'foundation', LEGACY_ENVIRONMENT_ID: replacement }, {}));
  validateEnvironmentInputs({ ...env, COMPONENT: 'state-backend' }, {});
  assert.throws(() => validateEnvironmentInputs({ ...env, COMPONENT: 'state-backend', LEGACY_ENVIRONMENT_ID: replacement }, {}));
  for (const component of ['state-recovery', 'state-recovery-group']) {
    validateEnvironmentInputs({ ...env, COMPONENT: component }, {});
    assert.throws(() => validateEnvironmentInputs({ ...env, COMPONENT: component, LEGACY_ENVIRONMENT_ID: replacement }, {}));
  }
});

test('only allows non-destructive state backend plans', () => {
  const imported = { resource_changes: [{ type: 'azurerm_storage_account', change: { actions: ['no-op'], importing: { id: 'existing' } } }] };
  validatePlanChanges(imported, 'foundation');
  for (const component of ['state-backend', 'state-recovery']) {
    for (const action of ['read', 'no-op', 'create']) {
      validatePlanChanges({ resource_changes: [{ type: 'azurerm_role_assignment', change: { actions: [action] } }] }, component);
    }
    assert.throws(() => validatePlanChanges(imported, component));
    validatePlanChanges({ resource_changes: [{ type: 'azurerm_storage_account', change: { actions: ['no-op'], importing: null } }] }, component);
    for (const actions of [['update'], ['delete'], ['forget'], ['delete', 'create']]) {
      assert.throws(() => validatePlanChanges({ resource_changes: [{ type: 'azurerm_role_assignment', change: { actions } }] }, component));
    }
  }
});

test('only allows the reviewed new backend resource group', () => {
  const group = {
    address: 'azurerm_resource_group.backend',
    mode: 'managed',
    type: 'azurerm_resource_group',
    change: { actions: ['create'] },
  };
  const invalid = [
    [],
    [group, group],
    [{ ...group, address: 'azurerm_resource_group.other' }],
    [{ ...group, mode: 'data' }],
    [{ ...group, type: 'azurerm_storage_account' }],
    [{ ...group, change: { actions: ['no-op'], importing: { id: 'existing' } } }],
    [{ ...group, change: { actions: ['no-op'] } }],
    [{ ...group, change: { actions: ['delete', 'create'] } }],
  ];
  for (const component of ['state-backend-group', 'state-recovery-group']) {
    validatePlanChanges({ resource_changes: [group] }, component);
    for (const changes of invalid) {
      assert.throws(() => validatePlanChanges({ resource_changes: changes }, component));
    }
  }
});

test('allows foundation deployment before the replacement environment but not during overlap', async () => {
  const env = { COMPONENT: 'foundation', LEGACY_ENVIRONMENT_ID: legacy, EXPECTED_ENVIRONMENT_ID: replacement };
  const runner = () => ({ status: 0, stdout: 'token' });
  await verifyNoOverlap(env, runner, '', async () => 404);
  await verifyNoOverlap(env, runner, '', async (id) => id === legacy ? 404 : 200);
  await assert.rejects(() => verifyNoOverlap(env, runner, '', async () => 200));
  await assert.rejects(() => verifyNoOverlap(env, runner, '', async (id) => id === legacy ? 404 : 403));
});

for (const component of ['state-backend', 'state-recovery', 'state-recovery-group']) test(`allows ${component} creation before the replacement environment without allowing overlap`, async () => {
  const env = { COMPONENT: component, LEGACY_ENVIRONMENT_ID: legacy, EXPECTED_ENVIRONMENT_ID: replacement };
  const runner = () => ({ status: 0, stdout: 'token' });
  await verifyNoOverlap(env, runner, '', async () => 404);
  await assert.rejects(() => verifyNoOverlap(env, runner, '', async () => 200));
});

function runnerFor(f, commands, uploads) {
  return (command, args) => {
    commands.push([command, ...args]);
    if (command === 'git') return { status: 0, stdout: commit, stderr: '' };
    if (command === 'az' && args[1] === 'container') return { status: 0, stdout: '{"properties":{"publicAccess":null}}', stderr: '' };
    if (command === 'gh') {
      const endpoint = args[1];
      const stdout = endpoint.endsWith('/deployment-branch-policies')
        ? JSON.stringify({ total_count: 1, branch_policies: [{ name: 'main', type: 'branch' }] })
        : endpoint.endsWith('/environments/development-terraform-apply') ? JSON.stringify(environment)
          : endpoint.includes('/actions/workflows/') ? JSON.stringify({ total_count: 1, workflow_runs: [{ id: 1, run_attempt: 1, head_sha: commit, event: 'push' }] })
            : endpoint.includes('/actions/runs/') ? JSON.stringify({ total_count: requiredJobs.length, jobs: requiredJobs.map((name) => ({ name, status: 'completed', conclusion: 'success' })) })
              : commit;
      return { status: 0, stdout, stderr: '' };
    }
    if (command === 'az' && args[0] === 'account') return { status: 0, stdout: 'private-access-token', stderr: '' };
    if (command === 'az' && args[2] === 'show') return { status: 0, stdout: new Date().toISOString(), stderr: '' };
    if (command === 'az' && args[2] === 'download') {
      const name = args[args.indexOf('--name') + 1];
      const content = name.endsWith('.tfplan') ? f.contents.plan : name.endsWith('.txt') ? f.contents.text : f.contents.metadata;
      writeFileSync(args[args.indexOf('--file') + 1], content);
    }
    if (command === 'az' && args[2] === 'upload') uploads.push({
      container: args[args.indexOf('--container-name') + 1],
      content: readFileSync(args[args.indexOf('--file') + 1], 'utf8'),
    });
    if (command === 'terraform' && args[1] === 'show') {
      return { status: 0, stdout: args[2] === '-json' ? '{"resource_changes":[]}' : f.contents.text.toString(), stderr: '' };
    }
    return { status: 0, stdout: '', stderr: '' };
  };
}

test('applies only the reviewed plan after checking no overlap', async () => {
  const f = fixture();
  const commands = [];
  const uploads = [];
  const original = console.log;
  const messages = [];
  console.log = (message) => messages.push(message);
  try {
    await runApply(f.env, runnerFor(f, commands, uploads), async (id, token) => {
      assert.equal(token, 'private-access-token');
      return id === legacy ? 404 : 200;
    });
    assert.equal(commands.filter(([command, , action]) => command === 'terraform' && action === 'apply').length, 1);
    assert.deepEqual(uploads, []);
    assert.doesNotMatch(messages.join('\n'), /private-access-token|private-plan-text/);
    assert.deepEqual(readdirSync(f.temp), []);
    assert.deepEqual(readdirSync(f.root), ['.terraform.lock.hcl']);
  } finally {
    console.log = original;
    f.cleanup();
  }
});

test('applies a plan bound to the staged Identity inputs', async () => {
  const f = fixture();
  const commands = [];
  const uploads = [];
  const original = console.log;
  console.log = () => {};
  try {
    const staged = {
      ...f.env,
      IDENTITY_INPUT_PROFILE: 'staged',
      IDENTITY_STAGED_TFVARS: f.env.PRIVATE_TFVARS,
      IDENTITY_STAGED_IMPORTS: f.env.PRIVATE_IMPORTS,
      PRIVATE_TFVARS: '',
      PRIVATE_IMPORTS: '',
    };
    await runApply(staged, runnerFor(f, commands, uploads), async (id) => id === legacy ? 404 : 200);
    assert.equal(commands.filter(([command, , action]) => command === 'terraform' && action === 'apply').length, 1);
    assert.deepEqual(uploads, []);
  } finally {
    console.log = original;
    f.cleanup();
  }
});

test('does not apply when the selected capacity mode differs from the reviewed plan', async () => {
  const f = fixture();
  const commands = [];
  const uploads = [];
  const original = console.error;
  console.error = () => {};
  try {
    await runApply({ ...f.env, CAPACITY_MODE: 'idle' }, runnerFor(f, commands, uploads), async () => 404);
    assert.equal(commands.filter(([command, , action]) => command === 'terraform' && action === 'apply').length, 0);
    assert.equal(uploads.length, 1);
    assert.equal(process.exitCode, 1);
  } finally {
    process.exitCode = 0;
    console.error = original;
    f.cleanup();
  }
});

for (const [description, status] of [
  ['the old environment still exists', async () => 200],
  ['access to the old environment cannot be verified', async () => 403],
  ['the replacement environment is missing', async () => 404],
]) {
  test(`does not apply when ${description}`, async () => {
    const f = fixture();
    const commands = [];
    const uploads = [];
    const original = console.error;
    console.error = () => {};
    try {
      await runApply(f.env, runnerFor(f, commands, uploads), status);
      assert.equal(commands.filter(([command, , action]) => command === 'terraform' && action === 'apply').length, 0);
      assert.equal(uploads.length, 1);
      assert.equal(uploads[0].container, 'private-diagnostics');
      assert.doesNotMatch(uploads[0].content, /private-access-token/);
      assert.equal(process.exitCode, 1);
    } finally {
      process.exitCode = 0;
      console.error = original;
      f.cleanup();
    }
  });
}

test('does not download plans from a public container', async () => {
  const f = fixture();
  const commands = [];
  const uploads = [];
  const baseRunner = runnerFor(f, commands, uploads);
  const runner = (command, args, options) => {
    if (command === 'az' && args[1] === 'container' &&
        args[args.indexOf('--name') + 1] === 'private-plans') {
      return { status: 0, stdout: '{"properties":{"publicAccess":"Blob"}}', stderr: '' };
    }
    return baseRunner(command, args, options);
  };
  const original = console.error;
  console.error = () => {};
  try {
    await runApply(f.env, runner, async () => 404);
    assert.equal(commands.filter(([command, , , action]) => command === 'az' && action === 'download').length, 0);
    assert.equal(commands.filter(([command, , action]) => command === 'terraform' && action === 'apply').length, 0);
    assert.equal(uploads.length, 1);
    assert.equal(uploads[0].container, 'private-diagnostics');
    assert.equal(process.exitCode, 1);
  } finally {
    process.exitCode = 0;
    console.error = original;
    f.cleanup();
  }
});

test('does not apply when the readable plan differs from the saved plan', async () => {
  const f = fixture();
  const commands = [];
  const uploads = [];
  const baseRunner = runnerFor(f, commands, uploads);
  const runner = (command, args, options) => {
    if (command === 'terraform' && args[1] === 'show' && args[2] === '-no-color') {
      return { status: 0, stdout: 'different-plan-text', stderr: '' };
    }
    return baseRunner(command, args, options);
  };
  const original = console.error;
  console.error = () => {};
  try {
    await runApply(f.env, runner, async () => 404);
    assert.equal(commands.filter(([command, , action]) => command === 'terraform' && action === 'apply').length, 0);
    assert.equal(uploads.length, 1);
    assert.equal(process.exitCode, 1);
  } finally {
    process.exitCode = 0;
    console.error = original;
    f.cleanup();
  }
});
