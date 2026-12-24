import { createHash } from 'node:crypto';
import { spawnSync } from 'node:child_process';
import {
  appendFileSync, existsSync, mkdtempSync, readFileSync, rmdirSync, rmSync, writeFileSync,
} from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

export const roots = {
  accounts: ['infra', 'terraform', 'accounts'],
  foundation: ['infra', 'terraform', 'shared-foundation'],
  'state-backend': ['infra', 'terraform', 'state-backend'],
  'state-backend-group': ['infra', 'terraform', 'state-backend-group'],
  'state-recovery': ['infra', 'terraform', 'state-backend'],
  'state-recovery-group': ['infra', 'terraform', 'state-backend-group'],
  identity: ['infra', 'terraform'],
  billing: ['infra', 'terraform'],
};
export const stateBackendComponents = ['state-backend', 'state-backend-group', 'state-recovery', 'state-recovery-group'];
export const stateBackendGroupComponents = ['state-backend-group', 'state-recovery-group'];
const requiredChecks = {
  accounts: { 'ci.yml': ['validate-accounts-terraform', 'build'] },
  foundation: { 'ci.yml': ['validate-shared-foundation-terraform', 'build'] },
  'state-backend': { 'ci.yml': ['validate-state-backend-terraform', 'build'] },
  'state-backend-group': { 'ci.yml': ['validate-state-backend-group-terraform', 'build'] },
  'state-recovery': { 'ci.yml': ['validate-state-backend-terraform', 'build'] },
  'state-recovery-group': { 'ci.yml': ['validate-state-backend-group-terraform', 'build'] },
  identity: {
    'ci.yml': [
      'validate-terraform', 'web', 'build-and-test',
      'scan-images (api, src/Identity.Api/Dockerfile)',
      'scan-images (worker, src/Identity.Worker/Dockerfile)',
      'scan-images (migrate, infra/Dockerfile.migrate)',
    ],
  },
  billing: {
    'ci.yml': ['test', 'container'],
    'terraform.yml': ['validate'],
    'migration-image.yml': ['smoke-test'],
  },
};

export function selectPrivateInputs(env) {
  const prefix = env.COMPONENT === 'identity' ? 'IDENTITY' : env.COMPONENT === 'billing' ? 'BILLING' : null;
  if (!prefix || !env[`${prefix}_INPUT_PROFILE`]) {
    return [env.PRIVATE_TFVARS, env.PRIVATE_IMPORTS];
  }
  const profile = env[`${prefix}_INPUT_PROFILE`];
  const selected = profile === 'staged' ? `${prefix}_STAGED` :
    prefix === 'BILLING' && profile === 'migration' ? 'BILLING_MIGRATION' : null;
  const variables = selected && env[`${selected}_TFVARS`];
  const imports = selected && env[`${selected}_IMPORTS`];
  if (!selected || !variables || !imports) {
    throw new Error('The selected input profile or private inputs are invalid.');
  }
  return [variables, imports];
}

export function prepareInputs(component, subscription, variablesJson, importsJson, capacityMode) {
  if (!Object.hasOwn(roots, component) || !/^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i.test(subscription)) {
    throw new Error('Invalid component or subscription configuration.');
  }
  let variables;
  let imports;
  try {
    variables = JSON.parse(variablesJson);
    imports = JSON.parse(importsJson);
  } catch {
    throw new Error('Terraform variables and imports must be valid JSON.');
  }
  if (!variables || Array.isArray(variables) || typeof variables !== 'object' || !Array.isArray(imports)) {
    throw new Error('Terraform variables and imports must be a JSON object and array.');
  }
  if (stateBackendComponents.includes(component) && imports.length !== 0) {
    throw new Error('The state backend root cannot import existing resources.');
  }
  if (variables.subscription_id &&
      (typeof variables.subscription_id !== 'string' || variables.subscription_id.toLowerCase() !== subscription.toLowerCase())) {
    throw new Error('Terraform subscription does not match the authenticated subscription.');
  }
  if (component === 'identity' && variables.environment && variables.environment !== 'development') {
    throw new Error('Identity Terraform must target development.');
  }
  if (component === 'identity') {
    if (!['testing', 'idle'].includes(capacityMode) || Object.hasOwn(variables, 'development_capacity_mode')) {
      throw new Error('Select an Identity capacity mode in the workflow; do not set it in private variables.');
    }
    variables.development_capacity_mode = capacityMode;
  } else if (capacityMode !== 'not-applicable') {
    throw new Error('Capacity mode must be not-applicable for other Terraform roots.');
  }
  variables.subscription_id = subscription;
  if (component === 'identity') variables.environment = 'development';

  const seen = new Set();
  const seenIds = new Set();
  const blocks = imports.map((item) => {
    const address = item?.address;
    const id = item?.id;
    const subscriptionId = typeof id === 'string' ? /^\/subscriptions\/([^/]+)\//i.exec(id)?.[1] : undefined;
    const roleImport = typeof id === 'string'
      ? /^\/subscriptions\/([a-z0-9-]+)\/providers\/Microsoft\.Authorization\/roleDefinitions\/([a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12})\|\/subscriptions\/([a-z0-9-]+)\/resourceGroups\/([a-z0-9_.()-]+)$/i.exec(id)
      : null;
    const validStarterRoleImport = component === 'billing' &&
      address === 'azurerm_role_definition.migration_starter[0]' &&
      roleImport &&
      roleImport[1].toLowerCase() === subscription.toLowerCase() &&
      roleImport[3].toLowerCase() === subscription.toLowerCase() &&
      typeof variables.migration_starter?.role_definition_id === 'string' &&
      roleImport[2].toLowerCase() === variables.migration_starter.role_definition_id.toLowerCase() &&
      typeof variables.resource_group_name === 'string' &&
      roleImport[4].toLowerCase() === variables.resource_group_name.toLowerCase();
    if (typeof address !== 'string' ||
        !/^[a-z][a-z0-9_]*\.[a-z][a-z0-9_]*(?:\[(?:[0-9]+|"[a-zA-Z0-9_.-]+")\])?$/.test(address) ||
        typeof id !== 'string' ||
        (!/^(?:\/subscriptions\/[a-zA-Z0-9-]+\/[a-zA-Z0-9_./()-]+|https:\/\/[a-z0-9]{3,24}\.blob\.core\.windows\.net\/[a-z0-9-]{3,63})$/.test(id) && !validStarterRoleImport) ||
        (subscriptionId && subscriptionId.toLowerCase() !== subscription.toLowerCase()) ||
        seen.has(address) || seenIds.has(id.toLowerCase())) {
      throw new Error('An import address or resource ID is invalid or duplicated.');
    }
    seen.add(address);
    seenIds.add(id.toLowerCase());
    return { to: address, id };
  });
  return { variables, imports: { import: blocks } };
}

export function hash(value) {
  return createHash('sha256').update(value).digest('hex');
}

export function validateSource(component, repository, commit, checkedOut, main) {
  if (!Object.hasOwn(roots, component) ||
      !/^[a-zA-Z0-9_.-]+\/[a-zA-Z0-9_.-]+$/.test(repository) ||
      !/^[a-f0-9]{40}$/.test(commit) || checkedOut !== commit || main !== commit) {
    throw new Error('The selected source is not the expected current main commit.');
  }
}

export function validateProtection(environment, policies, allowSelfReview = false) {
  const reviewers = environment?.protection_rules?.filter((rule) => rule.type === 'required_reviewers');
  if (environment?.can_admins_bypass !== false ||
      reviewers?.length !== 1 ||
      !(reviewers[0].prevent_self_review === true ||
        (allowSelfReview && reviewers[0].prevent_self_review === false)) ||
      !Array.isArray(reviewers[0].reviewers) || reviewers[0].reviewers.length === 0 ||
      environment.deployment_branch_policy?.protected_branches !== false ||
      environment.deployment_branch_policy?.custom_branch_policies !== true ||
      policies?.total_count !== 1 || !Array.isArray(policies.branch_policies) || policies.branch_policies.length !== 1 ||
      policies.branch_policies[0].name !== 'main' || policies.branch_policies[0].type !== 'branch') {
    throw new Error('The environment must require approval, disable administrator bypass, and allow only main; self-review requires explicit opt-in.');
  }
}

export function latestSourceRun(payload, commit) {
  if (!Number.isSafeInteger(payload?.total_count) || !Array.isArray(payload.workflow_runs) || payload.total_count > 100) {
    throw new Error('Source CI runs could not be verified.');
  }
  const runs = payload.workflow_runs
    .filter((run) => run.head_sha === commit && run.event === 'push')
    .sort((a, b) => (b.created_at || '').localeCompare(a.created_at || '') || b.id - a.id);
  const run = runs[0];
  if (!run || !Number.isSafeInteger(run.id) || !Number.isSafeInteger(run.run_attempt)) {
    throw new Error('A current-main source CI run is required.');
  }
  return run;
}

export function validateSourceJobs(payload, required) {
  if (!Number.isSafeInteger(payload?.total_count) || !Array.isArray(payload.jobs) || payload.total_count > 100) {
    throw new Error('Source CI jobs could not be verified.');
  }
  for (const name of required) {
    const jobs = payload.jobs.filter((job) => job.name === name);
    if (jobs.length !== 1 || jobs[0].status !== 'completed' || jobs[0].conclusion !== 'success') {
      throw new Error('A required current-main source CI job has not succeeded.');
    }
  }
}

function environmentId(id, subscription) {
  const match = /^\/subscriptions\/([a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12})\/resourceGroups\/([a-z0-9_.()-]+)\/providers\/Microsoft\.App\/managedEnvironments\/([a-z0-9-]+)$/i.exec(id);
  if (!match || match[1].toLowerCase() !== subscription.toLowerCase()) {
    throw new Error('A Container Apps environment ID is invalid or belongs to another subscription.');
  }
}

export function validateEnvironmentInputs(env, variables) {
  environmentId(env.LEGACY_ENVIRONMENT_ID, env.ARM_SUBSCRIPTION_ID);
  environmentId(env.EXPECTED_ENVIRONMENT_ID, env.ARM_SUBSCRIPTION_ID);
  if (env.LEGACY_ENVIRONMENT_ID.toLowerCase() === env.EXPECTED_ENVIRONMENT_ID.toLowerCase()) {
    throw new Error('The legacy and replacement environments must be distinct.');
  }
  if (env.COMPONENT === 'foundation' || stateBackendComponents.includes(env.COMPONENT)) return;
  let configured;
  if (env.COMPONENT === 'accounts') {
    configured = `/subscriptions/${env.ARM_SUBSCRIPTION_ID}/resourceGroups/${variables.resource_group_name}/providers/Microsoft.App/managedEnvironments/${variables.environment_name}`;
  } else {
    configured = env.COMPONENT === 'identity'
      ? variables.external_container_apps_environment_id
      : variables.container_app_environment_id;
  }
  if (typeof configured !== 'string' || configured.toLowerCase() !== env.EXPECTED_ENVIRONMENT_ID.toLowerCase()) {
    throw new Error('Terraform inputs do not target the reviewed replacement environment.');
  }
}

export function requireEnvironment(env, names) {
  for (const name of names) {
    if (!env[name]) throw new Error(`Missing required plan configuration: ${name}.`);
  }
}

export function execute(command, args, options, log, runner) {
  const result = runner(command, args, { ...options, encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
  if (result.stdout) appendFileSync(log, result.stdout, { mode: 0o600 });
  if (result.stderr) appendFileSync(log, result.stderr, { mode: 0o600 });
  if (result.error || result.status !== 0) throw new Error(`${command} failed; inspect the restricted diagnostic.`);
  return result.stdout.trim();
}

export function upload(env, file, name, log, runner) {
  execute('az', [
    'storage', 'blob', 'upload', '--account-name', env.PLAN_ACCOUNT,
    '--container-name', env.PLAN_CONTAINER, '--name', name, '--file', file,
    '--auth-mode', 'login', '--overwrite', 'false', '--only-show-errors', '--output', 'none',
  ], { env }, log, runner);
}

export function verifyPrivateContainer(env, account, container, log, runner) {
  const result = JSON.parse(execute('az', [
    'storage', 'container', 'show', '--account-name', account, '--name', container,
    '--auth-mode', 'login', '--only-show-errors', '--output', 'json',
  ], { env }, log, runner));
  if (!result?.properties || !Object.hasOwn(result.properties, 'publicAccess') ||
      (result.properties.publicAccess !== null && result.properties.publicAccess !== 'None')) {
    throw new Error('The restricted storage container permits anonymous access or its access cannot be verified.');
  }
}

export function verifyUnusedStateKey(env, log, runner) {
  const result = JSON.parse(execute('az', [
    'storage', 'blob', 'exists', '--account-name', env.STATE_ACCOUNT,
    '--container-name', env.STATE_CONTAINER, '--name', env.STATE_KEY,
    '--auth-mode', 'login', '--only-show-errors', '--output', 'json',
  ], { env }, log, runner));
  if (result?.exists !== false) {
    throw new Error('The new state backend requires an unused state key; review existing state separately.');
  }
  const history = JSON.parse(execute('az', [
    'storage', 'blob', 'list', '--account-name', env.STATE_ACCOUNT,
    '--container-name', env.STATE_CONTAINER, '--prefix', env.STATE_KEY,
    '--include', 'dsv', '--num-results', '*', '--auth-mode', 'login',
    '--query', '[].name', '--only-show-errors', '--output', 'json',
  ], { env }, log, runner));
  if (!Array.isArray(history) || history.some((name) => typeof name !== 'string' || name === env.STATE_KEY)) {
    throw new Error('The new state backend key has blob history or its history could not be verified.');
  }
}

export function verifyGuards(env, source, environmentName, log, runner) {
  const checkedOut = execute('git', ['rev-parse', 'HEAD'], { cwd: source, env }, log, runner);
  const main = execute('gh', ['api', `repos/${env.SOURCE_REPOSITORY}/git/ref/heads/main`, '--jq', '.object.sha'], { env }, log, runner);
  validateSource(env.COMPONENT, env.SOURCE_REPOSITORY, env.SOURCE_COMMIT, checkedOut, main);
  const workflowEnv = { ...env, GH_TOKEN: env.WORKFLOW_TOKEN };
  const workflowMain = execute('gh', ['api', `repos/${env.GITHUB_REPOSITORY}/git/ref/heads/main`, '--jq', '.object.sha'],
    { env: workflowEnv }, log, runner);
  validateSource('identity', env.GITHUB_REPOSITORY, env.WORKFLOW_COMMIT, env.WORKFLOW_COMMIT, workflowMain);
  const base = `repos/${env.GITHUB_REPOSITORY}/environments/${environmentName}`;
  const environment = JSON.parse(execute('gh', ['api', base], { env: workflowEnv }, log, runner));
  const policies = JSON.parse(execute('gh', ['api', `${base}/deployment-branch-policies`], { env: workflowEnv }, log, runner));
  validateProtection(environment, policies, env.ALLOW_DEVELOPMENT_SELF_REVIEW === 'true');
  for (const [workflow, names] of Object.entries(requiredChecks[env.COMPONENT])) {
    const runs = JSON.parse(execute('gh', [
      'api', `repos/${env.SOURCE_REPOSITORY}/actions/workflows/${workflow}/runs?head_sha=${env.SOURCE_COMMIT}&event=push&per_page=100`,
    ], { env }, log, runner));
    const run = latestSourceRun(runs, env.SOURCE_COMMIT);
    const jobs = JSON.parse(execute('gh', [
      'api', `repos/${env.SOURCE_REPOSITORY}/actions/runs/${run.id}/attempts/${run.run_attempt}/jobs?per_page=100`,
    ], { env }, log, runner));
    validateSourceJobs(jobs, names);
  }
}

export function runPlan(env = process.env, runner = spawnSync) {
  const [variables, imports] = selectPrivateInputs(env);
  requireEnvironment({ ...env, PRIVATE_TFVARS: variables, PRIVATE_IMPORTS: imports }, [
    'COMPONENT', 'CAPACITY_MODE', 'SOURCE_REPOSITORY', 'SOURCE_COMMIT', 'WORKFLOW_COMMIT', 'WORKFLOW_TOKEN',
    'GITHUB_REPOSITORY', 'GITHUB_WORKSPACE',
    'GITHUB_RUN_ID', 'GITHUB_RUN_ATTEMPT', 'GITHUB_OUTPUT', 'RUNNER_TEMP', 'GH_TOKEN',
    'ARM_CLIENT_ID', 'ARM_TENANT_ID', 'ARM_SUBSCRIPTION_ID',
    'STATE_ACCOUNT', 'STATE_CONTAINER', 'STATE_KEY', 'PLAN_ACCOUNT', 'PLAN_CONTAINER',
    'PRIVATE_TFVARS', 'PRIVATE_IMPORTS', 'LEGACY_ENVIRONMENT_ID', 'EXPECTED_ENVIRONMENT_ID',
  ]);
  if (!/^[0-9]+$/.test(env.GITHUB_RUN_ID) || !/^[0-9]+$/.test(env.GITHUB_RUN_ATTEMPT)) {
    throw new Error('Invalid workflow run identity.');
  }
  const prepared = prepareInputs(env.COMPONENT, env.ARM_SUBSCRIPTION_ID, variables, imports, env.CAPACITY_MODE);
  validateEnvironmentInputs(env, prepared.variables);
  const work = mkdtempSync(path.join(env.RUNNER_TEMP, 'development-plan-'));
  const log = path.join(work, 'diagnostic.txt');
  const vars = path.join(work, 'variables.tfvars.json');
  const binary = path.join(work, 'plan.tfplan');
  const text = path.join(work, 'plan.txt');
  const metadata = path.join(work, 'metadata.json');
  const source = path.join(env.GITHUB_WORKSPACE, 'terraform-source');
  const root = path.join(source, ...roots[env.COMPONENT]);
  const importFile = path.join(root, 'zz-development-imports.tf.json');
  const prefix = `${env.COMPONENT}/${env.GITHUB_RUN_ID}-${env.GITHUB_RUN_ATTEMPT}`;
  let importCreated = false;
  let diagnosticsSafe = false;
  writeFileSync(log, '', { mode: 0o600 });
  try {
    verifyPrivateContainer(env, env.PLAN_ACCOUNT, env.PLAN_CONTAINER, log, runner);
    diagnosticsSafe = true;
    verifyGuards(env, source, 'development-terraform-plan', log, runner);
    if (stateBackendComponents.includes(env.COMPONENT)) verifyUnusedStateKey(env, log, runner);
    if (existsSync(importFile)) throw new Error('The generated import file already exists.');
    writeFileSync(vars, JSON.stringify(prepared.variables), { mode: 0o600 });
    const tf = (args) => execute('terraform', [`-chdir=${root}`, ...args], { env }, log, runner);
    tf(['init', '-backend=false', '-input=false', '-lockfile=readonly', '-no-color']);
    tf(['validate', '-no-color']);
    tf(['test', '-no-color']);
    writeFileSync(importFile, JSON.stringify(prepared.imports), { mode: 0o600, flag: 'wx' });
    importCreated = true;
    tf([
      'init', '-reconfigure', '-input=false', '-lockfile=readonly', '-no-color',
      `-backend-config=storage_account_name=${env.STATE_ACCOUNT}`,
      `-backend-config=container_name=${env.STATE_CONTAINER}`,
      `-backend-config=key=${env.STATE_KEY}`,
    ]);
    tf(['plan', '-input=false', '-lock-timeout=5m', '-no-color', `-var-file=${vars}`, `-out=${binary}`]);
    const shown = runner('terraform', [`-chdir=${root}`, 'show', '-no-color', binary], {
      env, encoding: 'utf8', maxBuffer: 64 * 1024 * 1024,
    });
    if (shown.stderr) appendFileSync(log, shown.stderr, { mode: 0o600 });
    if (shown.error || shown.status !== 0) throw new Error('terraform show failed; inspect the restricted diagnostic.');
    writeFileSync(text, shown.stdout, { mode: 0o600 });
    const digest = hash(readFileSync(binary));
    writeFileSync(metadata, JSON.stringify({
      component: env.COMPONENT,
      sourceRepository: env.SOURCE_REPOSITORY,
      sourceCommit: env.SOURCE_COMMIT,
      workflowCommit: env.WORKFLOW_COMMIT,
      planSha256: digest,
      textSha256: hash(readFileSync(text)),
      variablesSha256: hash(readFileSync(vars)),
      importsSha256: hash(readFileSync(importFile)),
      backendSha256: hash(JSON.stringify([env.ARM_SUBSCRIPTION_ID, env.STATE_ACCOUNT, env.STATE_CONTAINER, env.STATE_KEY])),
      lockSha256: hash(readFileSync(path.join(root, '.terraform.lock.hcl'))),
      legacyEnvironmentId: env.LEGACY_ENVIRONMENT_ID,
      expectedEnvironmentId: env.EXPECTED_ENVIRONMENT_ID,
    }), { mode: 0o600 });
    upload(env, binary, `${prefix}.tfplan`, log, runner);
    upload(env, text, `${prefix}.txt`, log, runner);
    upload(env, metadata, `${prefix}.json`, log, runner);
    const metadataDigest = hash(readFileSync(metadata));
    appendFileSync(env.GITHUB_OUTPUT, `plan_run=${env.GITHUB_RUN_ID}-${env.GITHUB_RUN_ATTEMPT}\nplan_sha256=${digest}\nmetadata_sha256=${metadataDigest}\n`);
    console.log(`Plan run: ${env.GITHUB_RUN_ID}-${env.GITHUB_RUN_ATTEMPT}`);
    console.log(`Plan SHA-256: ${digest}`);
    console.log(`Metadata SHA-256: ${metadataDigest}`);
    console.log('Review the restricted text plan and its metadata. This workflow does not apply changes.');
  } catch (error) {
    appendFileSync(log, `${error.message}\n`, { mode: 0o600 });
    if (diagnosticsSafe) {
      try {
        upload(env, log, `${prefix}-diagnostic.txt`, log, runner);
        console.error('Plan failed; inspect the restricted diagnostic for this run.');
      } catch {
        console.error('Plan failed and its restricted diagnostic could not be uploaded.');
      }
    } else {
      console.error('Plan failed before private diagnostic storage could be verified; no diagnostic was uploaded.');
    }
    process.exitCode = 1;
  } finally {
    if (importCreated) rmSync(importFile);
    for (const file of [vars, binary, text, metadata, log]) {
      if (existsSync(file)) rmSync(file);
    }
    rmdirSync(work);
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) runPlan();
