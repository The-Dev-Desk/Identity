import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, mkdirSync, readFileSync, readdirSync, rmdirSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { hash, latestSourceRun, prepareInputs, runPlan, selectPrivateInputs, validateProtection, validateSource, validateSourceJobs, verifyGuards, verifyUnusedStateKey } from './development-terraform-plan.mjs';

const subscription = '11111111-2222-3333-4444-555555555555';
const commit = 'a'.repeat(40);
const legacyEnvironment = `/subscriptions/${subscription}/resourceGroups/old/providers/Microsoft.App/managedEnvironments/old`;
const replacementEnvironment = `/subscriptions/${subscription}/resourceGroups/new/providers/Microsoft.App/managedEnvironments/new`;
const imports = [{
  address: 'azurerm_user_assigned_identity.runtime["api"]',
  id: `/subscriptions/${subscription}/resourceGroups/example/providers/Microsoft.ManagedIdentity/userAssignedIdentities/example`,
}];
const protection = {
  can_admins_bypass: false,
  protection_rules: [{ type: 'required_reviewers', prevent_self_review: true, reviewers: [{ type: 'User' }] }],
  deployment_branch_policy: { protected_branches: false, custom_branch_policies: true },
};
const policies = { total_count: 1, branch_policies: [{ name: 'main', type: 'branch' }] };
const requiredJobs = [
  'validate-terraform', 'web', 'build-and-test',
  'scan-images (api, src/Identity.Api/Dockerfile)',
  'scan-images (worker, src/Identity.Worker/Dockerfile)',
  'scan-images (migrate, infra/Dockerfile.migrate)',
];

test('prepares development inputs and declarative imports', () => {
  const result = prepareInputs('identity', subscription, '{}', JSON.stringify(imports), 'testing');
  assert.equal(result.variables.environment, 'development');
  assert.equal(result.variables.development_capacity_mode, 'testing');
  assert.equal(result.variables.subscription_id, subscription);
  assert.equal(result.imports.import[0].to, 'azurerm_user_assigned_identity.runtime["api"]');
  assert.equal(result.imports.import[0].id, imports[0].id);
});

test('selects staged Identity inputs without replacing or falling back to existing inputs', () => {
  const env = {
    COMPONENT: 'identity',
    PRIVATE_TFVARS: '{"original":true}',
    PRIVATE_IMPORTS: '[]',
    IDENTITY_STAGED_TFVARS: '{"staged":true}',
    IDENTITY_STAGED_IMPORTS: '[]',
  };
  assert.deepEqual(selectPrivateInputs(env), [env.PRIVATE_TFVARS, env.PRIVATE_IMPORTS]);
  assert.deepEqual(selectPrivateInputs({ ...env, IDENTITY_INPUT_PROFILE: 'staged' }), [env.IDENTITY_STAGED_TFVARS, env.IDENTITY_STAGED_IMPORTS]);
  assert.throws(() => selectPrivateInputs({ ...env, IDENTITY_INPUT_PROFILE: 'other' }));
  assert.throws(() => selectPrivateInputs({ ...env, IDENTITY_INPUT_PROFILE: 'staged', IDENTITY_STAGED_TFVARS: '' }));
  assert.throws(() => selectPrivateInputs({ ...env, IDENTITY_INPUT_PROFILE: 'staged', IDENTITY_STAGED_IMPORTS: '' }));
  assert.deepEqual(selectPrivateInputs({ ...env, COMPONENT: 'billing', IDENTITY_INPUT_PROFILE: 'staged' }), [env.PRIVATE_TFVARS, env.PRIVATE_IMPORTS]);
});

test('selects independent Identity migration inputs and fails closed if incomplete', () => {
  const env = {
    COMPONENT: 'identity',
    IDENTITY_INPUT_PROFILE: 'migration',
    PRIVATE_TFVARS: '{"original":true}',
    PRIVATE_IMPORTS: '[]',
    IDENTITY_STAGED_TFVARS: '{"staged":true}',
    IDENTITY_STAGED_IMPORTS: '[]',
    IDENTITY_MIGRATION_TFVARS: '{"migration":true}',
    IDENTITY_MIGRATION_IMPORTS: '[]',
  };
  assert.deepEqual(selectPrivateInputs(env), [env.IDENTITY_MIGRATION_TFVARS, env.IDENTITY_MIGRATION_IMPORTS]);
  assert.throws(() => selectPrivateInputs({ ...env, IDENTITY_MIGRATION_TFVARS: '' }));
  assert.throws(() => selectPrivateInputs({ ...env, IDENTITY_MIGRATION_IMPORTS: '' }));
  assert.deepEqual(selectPrivateInputs({ ...env, COMPONENT: 'billing' }), [env.PRIVATE_TFVARS, env.PRIVATE_IMPORTS]);
});

test('selects only Billing staged inputs and fails closed on incomplete profiles', () => {
  const env = {
    COMPONENT: 'billing',
    PRIVATE_TFVARS: '{"original":true}',
    PRIVATE_IMPORTS: '[]',
    IDENTITY_INPUT_PROFILE: 'staged',
    IDENTITY_STAGED_TFVARS: '{"identity":true}',
    IDENTITY_STAGED_IMPORTS: '[]',
    BILLING_INPUT_PROFILE: 'staged',
    BILLING_STAGED_TFVARS: '{"billing":true}',
    BILLING_STAGED_IMPORTS: '[]',
    BILLING_MIGRATION_TFVARS: '{"migration":true}',
    BILLING_MIGRATION_IMPORTS: '[{"migration":true}]',
  };
  assert.deepEqual(selectPrivateInputs(env), [env.BILLING_STAGED_TFVARS, env.BILLING_STAGED_IMPORTS]);
  assert.deepEqual(selectPrivateInputs({ ...env, BILLING_INPUT_PROFILE: 'migration' }), [env.BILLING_MIGRATION_TFVARS, env.BILLING_MIGRATION_IMPORTS]);
  assert.throws(() => selectPrivateInputs({ ...env, BILLING_INPUT_PROFILE: 'migration', BILLING_MIGRATION_TFVARS: '' }));
  assert.throws(() => selectPrivateInputs({ ...env, BILLING_INPUT_PROFILE: 'migration', BILLING_MIGRATION_IMPORTS: '' }));
  assert.deepEqual(selectPrivateInputs({ ...env, BILLING_INPUT_PROFILE: '' }), [env.PRIVATE_TFVARS, env.PRIVATE_IMPORTS]);
  assert.throws(() => selectPrivateInputs({ ...env, BILLING_INPUT_PROFILE: 'other' }));
  assert.throws(() => selectPrivateInputs({ ...env, BILLING_STAGED_TFVARS: '' }));
  assert.throws(() => selectPrivateInputs({ ...env, BILLING_STAGED_IMPORTS: '' }));
  assert.deepEqual(selectPrivateInputs({ ...env, COMPONENT: 'foundation' }), [env.PRIVATE_TFVARS, env.PRIVATE_IMPORTS]);
});

test('rejects invalid inputs without including their contents in errors', () => {
  assert.throws(() => prepareInputs('identity', subscription, '{"secret":"PRIVATE"', '[]', 'testing'), (error) => {
    assert.doesNotMatch(error.message, /PRIVATE/);
    return true;
  });
  assert.throws(() => prepareInputs('identity', subscription, '{"environment":"production"}', '[]', 'testing'));
  assert.throws(() => prepareInputs('billing', subscription, '{"subscription_id":"other"}', '[]', 'not-applicable'));
  assert.throws(() => prepareInputs('billing', subscription, '{}', JSON.stringify([...imports, ...imports]), 'not-applicable'));
  assert.throws(() => prepareInputs('billing', subscription, '{}', JSON.stringify([imports[0], { ...imports[0], address: 'azurerm_user_assigned_identity.other' }]), 'not-applicable'));
  assert.throws(() => prepareInputs('billing', subscription, '{}', JSON.stringify([{ ...imports[0], address: 'x.y;bad' }]), 'not-applicable'));
  assert.throws(() => prepareInputs('billing', subscription, '{}', JSON.stringify([{ ...imports[0], id: '${unsafe}' }]), 'not-applicable'));
  assert.throws(() => prepareInputs('billing', subscription, '{}', JSON.stringify([{ ...imports[0], id: 'https://example.invalid/container' }]), 'not-applicable'));
  assert.throws(() => prepareInputs('billing', subscription, '{}', JSON.stringify([{ ...imports[0], id: imports[0].id.replace(subscription, 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee') }]), 'not-applicable'));
});

test('allows only the exact Billing starter role composite import in its configured scope', () => {
  const roleId = 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee';
  const variables = JSON.stringify({ resource_group_name: 'example', migration_starter: { role_definition_id: roleId } });
  const id = `/subscriptions/${subscription}/providers/Microsoft.Authorization/roleDefinitions/${roleId}|/subscriptions/${subscription}/resourceGroups/example`;
  const role = { address: 'azurerm_role_definition.migration_starter[0]', id };
  assert.equal(prepareInputs('billing', subscription, variables, JSON.stringify([role]), 'not-applicable').imports.import[0].id, id);
  for (const invalid of [
    { ...role, address: 'azurerm_role_definition.other[0]' },
    { ...role, id: id.replace('|/subscriptions/', '|/subscriptions/aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee/resourceGroups/x/../subscriptions/') },
    { ...role, id: id.replace('resourceGroups/example', 'resourceGroups/other') },
    { ...role, id: id.replace(roleId, 'ffffffff-bbbb-cccc-dddd-eeeeeeeeeeee') },
    { ...role, id: id.replace(`|/subscriptions/${subscription}`, '|/subscriptions/aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee') },
  ]) {
    assert.throws(() => prepareInputs('billing', subscription, variables, JSON.stringify([invalid]), 'not-applicable'));
  }
  assert.throws(() => prepareInputs('identity', subscription, variables, JSON.stringify([role]), 'idle'));
});

test('requires an explicit development capacity mode without conflicting private inputs', () => {
  assert.equal(prepareInputs('identity', subscription, '{}', '[]', 'idle').variables.development_capacity_mode, 'idle');
  for (const mode of [undefined, 'not-applicable', 'production', '']) {
    assert.throws(() => prepareInputs('identity', subscription, '{}', '[]', mode));
  }
  assert.throws(() => prepareInputs('identity', subscription, '{"development_capacity_mode":"testing"}', '[]', 'idle'));
  assert.throws(() => prepareInputs('billing', subscription, '{}', '[]', 'idle'));
  assert.equal(prepareInputs('billing', subscription, '{}', '[]', 'not-applicable').variables.development_capacity_mode, undefined);
});

test('prepares only new state backends and rejects imports or capacity changes', () => {
  for (const component of ['state-backend', 'state-backend-group', 'state-recovery', 'state-recovery-group']) {
    const prepared = prepareInputs(component, subscription, '{}', '[]', 'not-applicable');
    assert.equal(prepared.variables.subscription_id, subscription);
    assert.deepEqual(prepared.imports.import, []);
    assert.throws(() => prepareInputs(component, subscription, '{}', JSON.stringify(imports), 'not-applicable'));
    assert.throws(() => prepareInputs(component, subscription, '{}', '[]', 'testing'));
  }
});

test('requires a valid source at current main', () => {
  validateSource('accounts', 'example/platform', commit, commit, commit);
  assert.throws(() => validateSource('accounts', 'example/platform', commit, commit, 'b'.repeat(40)));
  assert.throws(() => validateSource('unknown', 'example/platform', commit, commit, commit));
});

test('requires approval and a main-only environment, with explicit opt-in for self-review', () => {
  validateProtection(protection, policies);
  const selfReview = {
    ...protection,
    protection_rules: [{ ...protection.protection_rules[0], prevent_self_review: false }],
  };
  validateProtection(selfReview, policies, true);
  assert.throws(() => validateProtection(selfReview, policies));
  assert.throws(() => validateProtection({
    ...protection,
    protection_rules: [{ ...protection.protection_rules[0], prevent_self_review: undefined }],
  }, policies, true));
  assert.throws(() => validateProtection({ ...protection, can_admins_bypass: true }, policies));
  assert.throws(() => validateProtection({ ...selfReview, protection_rules: [] }, policies, true));
  assert.throws(() => validateProtection(protection, { total_count: 1, branch_policies: [{ name: '*', type: 'branch' }] }));
  assert.throws(() => validateProtection(protection, { total_count: 2, branch_policies: [{ name: 'main', type: 'branch' }] }));
});

test('requires successful jobs from the latest current-main CI attempt', () => {
  const runs = { total_count: 1, workflow_runs: [{ id: 1, run_attempt: 2, head_sha: commit, event: 'push' }] };
  assert.equal(latestSourceRun(runs, commit).run_attempt, 2);
  const jobs = { total_count: 1, jobs: [{ name: 'validate', status: 'completed', conclusion: 'success' }] };
  validateSourceJobs(jobs, ['validate']);
  assert.throws(() => latestSourceRun(runs, 'b'.repeat(40)));
  assert.throws(() => validateSourceJobs(jobs, ['missing']));
  assert.throws(() => validateSourceJobs({ ...jobs, jobs: [{ ...jobs.jobs[0], conclusion: 'failure' }] }, ['validate']));
});

test('generated imports validate with Terraform', { skip: !process.env.TERRAFORM_TEST_BINARY }, () => {
  const dir = mkdtempSync(path.join(os.tmpdir(), 'terraform-import-test-'));
  const resource = path.join(dir, 'main.tf');
  const json = path.join(dir, 'imports.tf.json');
  try {
    writeFileSync(resource, 'resource "terraform_data" "test" {}');
    const prepared = prepareInputs('identity', subscription, '{}', JSON.stringify([{
      address: 'terraform_data.test',
      id: `/subscriptions/${subscription}/resourceGroups/example`,
    }]), 'testing');
    writeFileSync(json, JSON.stringify(prepared.imports));
    const result = spawnSync(process.env.TERRAFORM_TEST_BINARY, [`-chdir=${dir}`, 'validate', '-no-color'], { encoding: 'utf8' });
    assert.equal(result.status, 0, result.stderr || result.stdout);
  } finally {
    rmSync(resource);
    rmSync(json);
    rmdirSync(dir);
  }
});

function fixture() {
  const base = mkdtempSync(path.join(os.tmpdir(), 'identity-plan-test-'));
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
    GITHUB_RUN_ID: '123',
    GITHUB_RUN_ATTEMPT: '1',
    GITHUB_OUTPUT: path.join(base, 'github-output'),
    RUNNER_TEMP: temp,
    GH_TOKEN: 'test-token',
    ARM_CLIENT_ID: 'client',
    ARM_TENANT_ID: 'tenant',
    ARM_SUBSCRIPTION_ID: subscription,
    STATE_ACCOUNT: 'state',
    STATE_CONTAINER: 'state-container',
    STATE_KEY: 'identity.tfstate',
    PLAN_ACCOUNT: 'plans',
    PLAN_CONTAINER: 'private-plans',
    LEGACY_ENVIRONMENT_ID: legacyEnvironment,
    EXPECTED_ENVIRONMENT_ID: replacementEnvironment,
    PRIVATE_TFVARS: JSON.stringify({ example: 'private-value', external_container_apps_environment_id: replacementEnvironment }),
    PRIVATE_IMPORTS: JSON.stringify(imports),
  };
  return {
    env, root, temp,
    cleanup() {
      rmSync(env.GITHUB_OUTPUT, { force: true });
      rmSync(lock);
      rmdirSync(root);
      rmdirSync(infra);
      rmdirSync(source);
      rmdirSync(temp);
      rmdirSync(base);
    },
  };
}

function ghResult(args) {
  const endpoint = args[1];
  if (endpoint.endsWith('/deployment-branch-policies')) return JSON.stringify(policies);
  if (endpoint.endsWith('/environments/development-terraform-plan')) return JSON.stringify(protection);
  if (endpoint.includes('/actions/workflows/')) {
    return JSON.stringify({ total_count: 1, workflow_runs: [{ id: 1, run_attempt: 1, head_sha: commit, event: 'push' }] });
  }
  if (endpoint.includes('/actions/runs/')) {
    return JSON.stringify({ total_count: requiredJobs.length, jobs: requiredJobs.map((name) => ({ name, status: 'completed', conclusion: 'success' })) });
  }
  return commit;
}

test('passes the environment opt-in through to protection checks', () => {
  const f = fixture();
  delete f.env.ALLOW_DEVELOPMENT_SELF_REVIEW;
  const log = path.join(f.temp, 'diagnostic.txt');
  const runner = (command, args) => {
    if (command === 'git') return { status: 0, stdout: commit, stderr: '' };
    if (command === 'gh' && args[1].endsWith('/environments/development-terraform-plan')) {
      return {
        status: 0,
        stdout: JSON.stringify({
          ...protection,
          protection_rules: [{ ...protection.protection_rules[0], prevent_self_review: false }],
        }),
        stderr: '',
      };
    }
    return { status: 0, stdout: ghResult(args), stderr: '' };
  };
  try {
    assert.throws(() => verifyGuards(f.env, f.root, 'development-terraform-plan', log, runner));
    verifyGuards({ ...f.env, ALLOW_DEVELOPMENT_SELF_REVIEW: 'true' }, f.root, 'development-terraform-plan', log, runner);
  } finally {
    rmSync(log, { force: true });
    f.cleanup();
  }
});

for (const [component, validation] of [
  ['state-backend', 'validate-state-backend-terraform'],
  ['state-recovery', 'validate-state-backend-terraform'],
  ['state-recovery-group', 'validate-state-backend-group-terraform'],
]) test(`requires the ${component} source CI job before planning or applying`, () => {
  const f = fixture();
  f.env.COMPONENT = component;
  const log = path.join(f.temp, 'diagnostic.txt');
  let includeValidation = false;
  const runner = (command, args) => {
    if (command === 'git') return { status: 0, stdout: commit, stderr: '' };
    if (command === 'gh' && args[1].includes('/actions/runs/')) {
      const names = includeValidation ? ['build', validation] : ['build'];
      return {
        status: 0,
        stdout: JSON.stringify({ total_count: names.length, jobs: names.map((name) => ({ name, status: 'completed', conclusion: 'success' })) }),
        stderr: '',
      };
    }
    return { status: 0, stdout: ghResult(args), stderr: '' };
  };
  try {
    assert.throws(() => verifyGuards(f.env, f.root, 'development-terraform-plan', log, runner));
    includeValidation = true;
    verifyGuards(f.env, f.root, 'development-terraform-plan', log, runner);
  } finally {
    rmSync(log, { force: true });
    f.cleanup();
  }
});

test('requires a demonstrably unused state key before planning a new backend', () => {
  const f = fixture();
  const log = path.join(f.temp, 'diagnostic.txt');
  const runner = (result, history = []) => (command, args) => {
    assert.equal(command, 'az');
    assert.deepEqual(args.slice(0, 2), ['storage', 'blob']);
    if (args[2] === 'exists') return { status: 0, stdout: JSON.stringify(result), stderr: '' };
    assert.equal(args[2], 'list');
    assert.ok(args.includes('dsv'));
    return { status: 0, stdout: JSON.stringify(history), stderr: '' };
  };
  try {
    verifyUnusedStateKey(f.env, log, runner({ exists: false }));
    verifyUnusedStateKey(f.env, log, runner({ exists: false }, [`${f.env.STATE_KEY}.other`]));
    assert.throws(() => verifyUnusedStateKey(f.env, log, runner({ exists: true })));
    assert.throws(() => verifyUnusedStateKey(f.env, log, runner({})));
    assert.throws(() => verifyUnusedStateKey(f.env, log, runner({ exists: false }, [f.env.STATE_KEY])));
    assert.throws(() => verifyUnusedStateKey(f.env, log, runner({ exists: false }, {})));
    assert.throws(() => verifyUnusedStateKey(f.env, log, () => ({ status: 1, stderr: 'private error' })));
  } finally {
    rmSync(log, { force: true });
    f.cleanup();
  }
});

test('wires the state backend through protected plan and apply workflows', () => {
  for (const name of ['plan', 'apply']) {
    const workflow = readFileSync(new URL(`../.github/workflows/terraform-development-${name}.yml`, import.meta.url), 'utf8');
    assert.match(workflow, /options: \[state-backend-group, state-backend, state-recovery-group, state-recovery, foundation, accounts, identity, billing\]/);
    assert.match(workflow, /ARM_RESOURCE_PROVIDER_REGISTRATIONS: "none"/);
    assert.doesNotMatch(workflow, /ARM_SKIP_PROVIDER_REGISTRATION/);
    for (const [component, prefix] of [['state-backend', 'STATE_BACKEND'], ['state-backend-group', 'STATE_BACKEND_GROUP'], ['state-recovery', 'STATE_RECOVERY'], ['state-recovery-group', 'STATE_RECOVERY_GROUP']]) {
      for (const suffix of ['SOURCE_COMMIT', 'STATE_KEY', 'TFVARS', 'IMPORTS']) {
        assert.match(workflow, new RegExp(`inputs\\.component == '${component}' && secrets\\.${prefix}_${suffix}`));
      }
    }
    for (const field of ['SOURCE_REPOSITORY:', 'if: inputs.component', 'token:', 'GH_TOKEN:']) {
      const line = workflow.split(/\r?\n/).find((value) => value.trimStart().startsWith(field));
      for (const component of ['state-recovery', 'state-recovery-group']) {
        assert.ok(line?.includes(`inputs.component == '${component}'`), `${name}: ${field} must select ${component}`);
      }
    }
    assert.match(workflow, /if: inputs\.component == 'state-backend-group' \|\| inputs\.component == 'state-backend'/);
  }
});

test('exposes private Terraform inputs only to the plan or apply step', () => {
  for (const name of ['plan', 'apply']) {
    const workflow = readFileSync(new URL(`../.github/workflows/terraform-development-${name}.yml`, import.meta.url), 'utf8');
    const [job, steps] = workflow.split(/^    steps:\r?$/m);
    assert.ok(steps, `${name} workflow must have steps`);
    const step = steps.split(name === 'plan' ? '      - name: Create restricted plan' : '      - name: Apply exact reviewed plan')[1];
    assert.ok(step, `${name} workflow must have its Terraform step`);
    for (const variable of ['WORKFLOW_TOKEN', 'ARM_CLIENT_ID', 'ARM_TENANT_ID', 'ARM_SUBSCRIPTION_ID', 'STATE_ACCOUNT', 'PLAN_ACCOUNT', 'PRIVATE_TFVARS', 'PRIVATE_IMPORTS', 'IDENTITY_INPUT_PROFILE', 'IDENTITY_STAGED_TFVARS', 'IDENTITY_STAGED_IMPORTS', 'IDENTITY_MIGRATION_TFVARS', 'IDENTITY_MIGRATION_IMPORTS', 'BILLING_INPUT_PROFILE', 'BILLING_STAGED_TFVARS', 'BILLING_STAGED_IMPORTS', 'BILLING_MIGRATION_TFVARS', 'BILLING_MIGRATION_IMPORTS', 'LEGACY_ENVIRONMENT_ID', 'EXPECTED_ENVIRONMENT_ID']) {
      assert.doesNotMatch(job, new RegExp(`^      ${variable}:`, 'm'));
      assert.match(step, new RegExp(`^          ${variable}:`, 'm'));
    }
    for (const [variable, source] of [['BILLING_INPUT_PROFILE', 'vars.BILLING_INPUT_PROFILE'], ['BILLING_STAGED_TFVARS', 'secrets.BILLING_STAGED_TFVARS'], ['BILLING_STAGED_IMPORTS', 'secrets.BILLING_STAGED_IMPORTS'], ['BILLING_MIGRATION_TFVARS', 'secrets.BILLING_MIGRATION_TFVARS'], ['BILLING_MIGRATION_IMPORTS', 'secrets.BILLING_MIGRATION_IMPORTS']]) {
      assert.ok(step.includes(`${variable}: \${{ inputs.component == 'billing' && ${source} || '' }}`));
    }
    for (const suffix of ['TFVARS', 'IMPORTS']) {
      assert.ok(step.includes(`IDENTITY_MIGRATION_${suffix}: \${{ inputs.component == 'identity' && secrets.IDENTITY_MIGRATION_${suffix} || '' }}`));
    }
  }
});

test('does not fall back to another component when private settings are missing', () => {
  for (const name of ['plan', 'apply']) {
    const workflow = readFileSync(new URL(`../.github/workflows/terraform-development-${name}.yml`, import.meta.url), 'utf8');
    for (const [variable, suffix] of [['STATE_KEY', 'STATE_KEY'], ['PRIVATE_TFVARS', 'TFVARS'], ['PRIVATE_IMPORTS', 'IMPORTS']]) {
      const line = workflow.split(/\r?\n/).find((value) => value.trimStart().startsWith(`${variable}:`));
      assert.ok(line, `${name} workflow must provide ${variable}`);
      for (const [component, prefix] of [['state-backend-group', 'STATE_BACKEND_GROUP'], ['state-backend', 'STATE_BACKEND'], ['state-recovery-group', 'STATE_RECOVERY_GROUP'], ['state-recovery', 'STATE_RECOVERY'], ['foundation', 'FOUNDATION'], ['accounts', 'ACCOUNTS'], ['billing', 'BILLING'], ['identity', 'IDENTITY']]) {
        assert.ok(line.includes(`inputs.component == '${component}' && secrets.${prefix}_${suffix}`));
      }
      assert.match(line, /\|\| '' \}\}$/);
    }
    for (const [variable, identityValue] of [['SOURCE_REPOSITORY', 'github.repository'], ['SOURCE_COMMIT', 'github.sha']]) {
      const line = workflow.split(/\r?\n/).find((value) => value.trimStart().startsWith(`${variable}:`));
      assert.ok(line?.includes(`inputs.component == 'identity' && ${identityValue} || ''`));
      const suffix = variable === 'SOURCE_REPOSITORY' ? 'SOURCE_REPOSITORY' : 'SOURCE_COMMIT';
      assert.ok(line?.includes(`inputs.component == 'billing' && (vars.BILLING_INPUT_PROFILE == 'migration' && secrets.BILLING_MIGRATION_${suffix} || vars.BILLING_INPUT_PROFILE == 'staged' && secrets.BILLING_STAGED_${suffix} || vars.BILLING_INPUT_PROFILE == '' && secrets.BILLING_${suffix})`));
    }
  }
});

test('queues Terraform, deployment, and migration jobs in the same concurrency group', () => {
  for (const name of ['ci', 'migrate-development', 'terraform-development-plan', 'terraform-development-apply', 'teardown-development-environment']) {
    const workflow = readFileSync(new URL(`../.github/workflows/${name}.yml`, import.meta.url), 'utf8');
    assert.match(workflow, /group: development-deployment\r?\n\s+cancel-in-progress: false\r?\n\s+queue: max/);
    if (name.startsWith('terraform-') || name === 'teardown-development-environment') {
      assert.match(workflow, /group: development-terraform\r?\n\s+cancel-in-progress: false\r?\n\s+queue: max/);
    }
  }
});

test('capacity workflow invokes the protected plan before the bound apply', () => {
  const workflow = readFileSync(new URL('../.github/workflows/development-capacity.yml', import.meta.url), 'utf8');
  assert.match(workflow, /uses: \.\/\.github\/workflows\/terraform-development-plan\.yml/);
  assert.match(workflow, /needs: plan/);
  assert.match(workflow, /uses: \.\/\.github\/workflows\/terraform-development-apply\.yml/);
  for (const field of ['plan_run', 'plan_sha256', 'metadata_sha256']) {
    assert.ok(workflow.includes(`${field}: \${{ needs.plan.outputs.${field} }}`));
  }
});

for (const profile of ['', 'staged', 'migration']) test(`uploads only restricted plan files using ${profile || 'original'} inputs and cleans temporary inputs`, () => {
  const f = fixture();
  if (profile) {
    const prefix = `IDENTITY_${profile.toUpperCase()}`;
    Object.assign(f.env, {
      IDENTITY_INPUT_PROFILE: profile,
      [`${prefix}_TFVARS`]: f.env.PRIVATE_TFVARS,
      [`${prefix}_IMPORTS`]: f.env.PRIVATE_IMPORTS,
      PRIVATE_TFVARS: '',
      PRIVATE_IMPORTS: '',
    });
  }
  const uploads = new Map();
  const commands = [];
  const runner = (command, args) => {
    commands.push([command, ...args]);
    if (command === 'az' && args[1] === 'container') return { status: 0, stdout: '{"properties":{"publicAccess":null}}', stderr: '' };
    if (command === 'git' || command === 'gh') return { status: 0, stdout: command === 'gh' ? ghResult(args) : commit, stderr: '' };
    if (command === 'terraform' && args[1] === 'plan') {
      const variables = JSON.parse(readFileSync(args.find((arg) => arg.startsWith('-var-file=')).slice(10), 'utf8'));
      assert.equal(variables.example, 'private-value');
      assert.equal(variables.environment, 'development');
      assert.equal(variables.development_capacity_mode, 'testing');
      assert.equal(JSON.parse(readFileSync(path.join(f.root, 'zz-development-imports.tf.json'), 'utf8')).import.length, 1);
      writeFileSync(args.find((arg) => arg.startsWith('-out=')).slice(5), 'saved-plan');
    }
    if (command === 'terraform' && args[1] === 'show') return { status: 0, stdout: 'private-plan-text', stderr: '' };
    if (command === 'az') uploads.set(args[args.indexOf('--name') + 1], readFileSync(args[args.indexOf('--file') + 1], 'utf8'));
    return { status: 0, stdout: '', stderr: '' };
  };
  const original = console.log;
  const messages = [];
  console.log = (message) => messages.push(message);
  try {
    runPlan(f.env, runner);
    assert.deepEqual([...uploads.keys()], ['identity/123-1.tfplan', 'identity/123-1.txt', 'identity/123-1.json']);
    assert.equal(uploads.get('identity/123-1.txt'), 'private-plan-text');
    assert.equal(JSON.parse(uploads.get('identity/123-1.json')).sourceCommit, commit);
    assert.equal(JSON.parse(uploads.get('identity/123-1.json')).workflowCommit, f.env.WORKFLOW_COMMIT);
    assert.equal(
      readFileSync(f.env.GITHUB_OUTPUT, 'utf8'),
      `plan_run=123-1\nplan_sha256=${hash(uploads.get('identity/123-1.tfplan'))}\nmetadata_sha256=${hash(uploads.get('identity/123-1.json'))}\n`,
    );
    assert.ok(commands.some(([command, , action]) => command === 'terraform' && action === 'test'));
    assert.doesNotMatch(messages.join('\n'), /private-value|private-plan-text|test-token/);
    assert.deepEqual(readdirSync(f.temp), []);
    assert.deepEqual(readdirSync(f.root), ['.terraform.lock.hcl']);
  } finally {
    console.log = original;
    f.cleanup();
  }
});

test('uploads a private diagnostic and does not upload a plan when validation fails', () => {
  const f = fixture();
  const uploads = [];
  const runner = (command, args) => {
    if (command === 'az' && args[1] === 'container') return { status: 0, stdout: '{"properties":{"publicAccess":null}}', stderr: '' };
    if (command === 'git' || command === 'gh') return { status: 0, stdout: command === 'gh' ? ghResult(args) : commit, stderr: '' };
    if (command === 'terraform' && args[1] === 'validate') return { status: 1, stdout: '', stderr: 'private diagnostic' };
    if (command === 'az') uploads.push(args[args.indexOf('--name') + 1]);
    return { status: 0, stdout: '', stderr: '' };
  };
  const original = console.error;
  const messages = [];
  console.error = (message) => messages.push(message);
  try {
    runPlan(f.env, runner);
    assert.deepEqual(uploads, ['identity/123-1-diagnostic.txt']);
    assert.doesNotMatch(messages.join('\n'), /private diagnostic/);
    assert.equal(process.exitCode, 1);
    assert.deepEqual(readdirSync(f.temp), []);
  } finally {
    process.exitCode = 0;
    console.error = original;
    f.cleanup();
  }
});

for (const component of ['state-backend', 'state-backend-group', 'state-recovery', 'state-recovery-group']) test(`does not plan ${component} over an existing state blob`, () => {
  const f = fixture();
  Object.assign(f.env, {
    COMPONENT: component,
    CAPACITY_MODE: 'not-applicable',
    PRIVATE_TFVARS: '{}',
    PRIVATE_IMPORTS: '[]',
  });
  const commands = [];
  const uploads = [];
  const runner = (command, args) => {
    commands.push([command, ...args]);
    if (command === 'git') return { status: 0, stdout: commit, stderr: '' };
    if (command === 'gh' && args[1].includes('/actions/runs/')) {
      const names = ['build', `validate-${component.replace('state-recovery', 'state-backend')}-terraform`];
      return { status: 0, stdout: JSON.stringify({ total_count: names.length, jobs: names.map((name) => ({ name, status: 'completed', conclusion: 'success' })) }), stderr: '' };
    }
    if (command === 'gh') return { status: 0, stdout: ghResult(args), stderr: '' };
    if (command === 'az' && args[1] === 'container') return { status: 0, stdout: '{"properties":{"publicAccess":null}}', stderr: '' };
    if (command === 'az' && args[2] === 'exists') return { status: 0, stdout: '{"exists":true}', stderr: '' };
    if (command === 'az' && args[2] === 'upload') uploads.push(args[args.indexOf('--name') + 1]);
    return { status: 0, stdout: '', stderr: '' };
  };
  const original = console.error;
  console.error = () => {};
  try {
    runPlan(f.env, runner);
    assert.equal(process.exitCode, 1);
    assert.equal(commands.some(([command]) => command === 'terraform'), false);
    assert.deepEqual(uploads, [`${component}/123-1-diagnostic.txt`]);
    assert.deepEqual(readdirSync(f.temp), []);
  } finally {
    process.exitCode = 0;
    console.error = original;
    f.cleanup();
  }
});

test('does not upload diagnostics when the plan container is public', () => {
  const f = fixture();
  const uploads = [];
  const runner = (command, args) => {
    if (command === 'az' && args[1] === 'container') return { status: 0, stdout: '{"properties":{"publicAccess":"Blob"}}', stderr: '' };
    if (command === 'az' && args[2] === 'upload') uploads.push(true);
    return { status: 0, stdout: '', stderr: '' };
  };
  const original = console.error;
  console.error = () => {};
  try {
    runPlan(f.env, runner);
    assert.deepEqual(uploads, []);
    assert.equal(process.exitCode, 1);
    assert.deepEqual(readdirSync(f.temp), []);
  } finally {
    process.exitCode = 0;
    console.error = original;
    f.cleanup();
  }
});
