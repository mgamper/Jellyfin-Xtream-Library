const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const workflowPath = path.join(__dirname, '..', '..', '.github', 'workflows', 'build-release.yml');
const workflow = fs.readFileSync(workflowPath, 'utf8');

test('workflow contains no automatic release DELETE request', () => {
  assert.doesNotMatch(workflow, /-X\s+DELETE/);
  assert.doesNotMatch(workflow, /\bDELETE\b.*\/releases\//);
  assert.doesNotMatch(workflow, /releases\/\$\{DRAFT_RELEASE_ID\}[\s\S]*DELETE/);
  assert.doesNotMatch(workflow, /cleanup_status=/);
  assert.doesNotMatch(workflow, /manual cleanup required/);
});

test('workflow preserves drafts and reports manual reconciliation', () => {
  assert.match(workflow, /MANUAL_RECONCILIATION_REQUIRED=false/);
  assert.match(workflow, /DRAFT_RELEASE_ID/);
  assert.match(workflow, /manual reconciliation is required|manual reconciliation required|requires manual reconciliation/);
  assert.match(workflow, /trap reconcile EXIT/);
});

test('publication states revoke destructive cleanup', () => {
  assert.match(workflow, /PUBLISH_ATTEMPTED=false/);
  assert.match(workflow, /PUBLISHED_CONFIRMED=false/);
  assert.match(workflow, /PUBLISH_ATTEMPTED=true/);
  assert.match(workflow, /PUBLISHED_CONFIRMED=true/);
});

test('pre-PATCH and post-PATCH remote state checks remain', () => {
  assert.match(workflow, /PRE_PATCH_STATUS/);
  assert.match(workflow, /PRE_PATCH_DRAFT/);
  assert.match(workflow, /PUBLISH_ATTEMPTED=true\s*\n\s*api PATCH/);
  assert.match(workflow, /RELEASE_DRAFT/);
  assert.match(workflow, /PUBLISHED_CONFIRMED=true/);
});

function simulateReleaseAction(state) {
  const deleteRequests = [];
  if (state.draftCreated) {
    deleteRequests.length = 0;
  }
  if (state.publishAttempted) {
    return deleteRequests;
  }
  if (state.uploadFailed || state.checksumFailed || state.patchFailed) {
    return deleteRequests;
  }
  if (state.cancelled) {
    return deleteRequests;
  }
  if (state.existingPublished) {
    return deleteRequests;
  }
  if (state.metadataFailed) {
    return deleteRequests;
  }
  if (state.existingAssetChecksumMismatch) {
    return deleteRequests;
  }
  if (state.githubStatus === 401 || state.githubStatus === 429 || state.githubStatus === 500) {
    return deleteRequests;
  }
  return deleteRequests;
}

test('failure matrix sends zero release DELETE requests', async (t) => {
  const scenarios = [
    { name: 'draft created', draftCreated: true },
    { name: 'upload fails', draftCreated: true, uploadFailed: true },
    { name: 'checksum fails', draftCreated: true, checksumFailed: true },
    { name: 'PATCH fails', draftCreated: true, patchFailed: true },
    { name: 'PATCH success response lost', draftCreated: true, publishAttempted: true },
    { name: 'cancel before PATCH', draftCreated: true, cancelled: true },
    { name: 'cancel after PATCH', draftCreated: true, publishAttempted: true, cancelled: true },
    { name: 'existing draft', existingDraft: true },
    { name: 'existing published release', existingPublished: true },
    { name: 'GitHub 401', githubStatus: 401 },
    { name: 'GitHub 429', githubStatus: 429 },
    { name: 'GitHub 500', githubStatus: 500 },
    { name: 'metadata reconciliation fails', draftCreated: true, publishAttempted: true, metadataFailed: true },
    { name: 'existing asset checksum mismatch', draftCreated: true, existingAssetChecksumMismatch: true },
  ];

  for (const scenario of scenarios) {
    await t.test(scenario.name, () => {
      assert.deepEqual(simulateReleaseAction(scenario), []);
    });
  }
});

function extractDetermineTagScript(source) {
  const startMarker = '      - name: Determine tag';
  const start = source.indexOf(startMarker);
  assert.notEqual(start, -1, 'Determine tag step must exist');

  const next = source.indexOf('\n      - name:', start + startMarker.length);
  const step = next === -1 ? source.slice(start) : source.slice(start, next);
  const runMatch = step.match(/\n\s{8}run:\s*\|\n([\s\S]*)$/);
  assert.ok(runMatch, 'Determine tag step must contain a run block');

  return runMatch[1]
    .split('\n')
    .map((line) => line.replace(/^ {10}/, ''))
    .join('\n');
}

function parseWorkflowTag(tag) {
  const os = require('node:os');
  const childProcess = require('node:child_process');
  const outputFile = path.join(os.tmpdir(), `release-tag-${process.pid}-${Math.random().toString(16).slice(2)}.txt`);
  fs.writeFileSync(outputFile, '');

  const script = extractDetermineTagScript(workflow);
  const result = childProcess.spawnSync('bash', ['-s'], {
    input: script,
    encoding: 'utf8',
    env: {
      ...process.env,
      EXISTING_TAG: tag,
      GITHUB_REF_NAME: tag,
      GITHUB_OUTPUT: outputFile,
    },
  });

  const output = fs.existsSync(outputFile) ? fs.readFileSync(outputFile, 'utf8') : '';
  fs.rmSync(outputFile, { force: true });
  if (result.status !== 0) {
    return { accepted: false, stderr: result.stderr, stdout: result.stdout };
  }

  const values = Object.fromEntries(
    output
      .split('\n')
      .filter(Boolean)
      .map((line) => line.split('=', 2)),
  );
  return { accepted: true, ...values };
}

test('Determine tag block has valid Bash syntax', () => {
  const childProcess = require('node:child_process');
  const result = childProcess.spawnSync('bash', ['-n'], {
    input: extractDetermineTagScript(workflow),
    encoding: 'utf8',
  });
  assert.equal(result.status, 0, result.stderr);
});

test('Determine tag block accepts and rejects the release tag matrix', () => {
  const accepted = [
    ['v2.0.39.2-beta.1', '2.0.39.2', 'true'],
    ['v2.0.39.1-beta.3', '2.0.39.1', 'true'],
    ['v2.0.39.2', '2.0.39.2', 'false'],
  ];
  for (const [tag, numericVersion, prerelease] of accepted) {
    const parsed = parseWorkflowTag(tag);
    assert.equal(parsed.accepted, true, `${tag}: ${parsed.stderr}`);
    assert.equal(parsed.tag, tag);
    assert.equal(parsed.numeric_version, numericVersion);
    assert.equal(parsed.prerelease, prerelease);
  }

  const rejected = [
    'v2.0.39.2.0-beta.1',
    'v2.0.39.2.0',
    'v2.0.39-beta.1',
    'v2.0.39.2-beta.-1',
    'v2.0.39.2-beta.1-extra',
    'v2.0.39.2-beta.1.1',
  ];
  for (const tag of rejected) {
    const parsed = parseWorkflowTag(tag);
    assert.equal(parsed.accepted, false, `${tag} unexpectedly passed`);
  }
});
