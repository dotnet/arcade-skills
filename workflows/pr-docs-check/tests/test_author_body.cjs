const assert = require('node:assert/strict');
const { test } = require('node:test');
const fs = require('node:fs');
const path = require('node:path');
const { authorBody } = require('../scripts/author_body.cjs');

const original = 'Source: dotnet/aspnetcore#42\n\nGenerated explanation\n\nHuman edits\n\n> gh-aw attribution\n';
const author = { type: 'User', login: 'contributor' };
const options = { markerId: 'aspnetcore-pr-docs-check', expectedSourceRepository: 'dotnet/aspnetcore' };
const update = (body, user = author) => authorBody(body, user, 'dotnet/aspnetcore', 42, options);

test('new drafts retain the whole generated description and gh-aw attribution', () => {
  const body = update(original);
  assert.ok(body.startsWith(original));
  assert.ok(body.includes('@contributor, this draft documents your source change'));
  assert.ok(body.includes('Please inspect this draft'));
});

test('repeated attribution is byte-for-byte idempotent', () => {
  const body = update(original);
  assert.equal(update(body), body);
  assert.equal(body.split('@contributor').length - 1, 1);
});

test('updated drafts preserve human edits before and after the managed section', () => {
  const body = `${update(original)}\n\nLater human note`;
  const updated = update(body, { type: 'User', login: 'another-author' });
  assert.ok(updated.startsWith(original));
  assert.ok(updated.endsWith('\n\nLater human note'));
  assert.ok(updated.includes('@another-author'));
  assert.ok(!updated.includes('@contributor'));
  assert.equal(update(updated, { type: 'User', login: 'another-author' }), updated);
});

test('duplicate complete managed sections collapse without deleting adjacent human text', () => {
  const section = update('').slice(2);
  const body = `${original}${section}\nHuman note\n${section}\nHuman tail`;
  const updated = update(body);
  assert.equal(updated.split('@contributor').length - 1, 1);
  assert.ok(updated.includes('\nHuman note\n'));
  assert.ok(updated.endsWith('\nHuman tail'));
});

test('bot and missing authors are not mentioned', () => {
  for (const user of [
    { type: 'Bot', login: 'service[bot]' },
    { type: 'Bot', login: 'service' },
    { type: 'User', login: 'service[bot]' },
    null,
  ]) {
    assert.equal(update(original, user), original);
  }
});

test('malformed sections and invalid identities fail without replacing human text', () => {
  for (const body of [
    `${original}<!-- aspnetcore-pr-docs-check-author -->`,
    `${original}<!-- /aspnetcore-pr-docs-check-author -->`,
    `${original}<!-- /aspnetcore-pr-docs-check-author --><!-- aspnetcore-pr-docs-check-author --><!-- /aspnetcore-pr-docs-check-author -->`,
    `${original}<!-- aspnetcore-pr-docs-check-author --><!-- aspnetcore-pr-docs-check-author --><!-- /aspnetcore-pr-docs-check-author -->`,
  ]) {
    assert.throws(() => update(body), /managed author section/);
  }
  assert.throws(() => update(original, { type: 'User', login: 'not a login' }), /Invalid GitHub author/);
  assert.throws(() => authorBody(original, author, 'other/repo', 42, options), /Invalid source identity/);
  assert.equal(
    authorBody(original, author, 'DotNet/AspNetCore', 42, options),
    authorBody(original, author, 'DotNet/AspNetCore', 42, { ...options, expectedSourceRepository: 'dotnet/aspnetcore' }));
  assert.throws(() => authorBody(original, author, 'dotnet/aspnetcore', 42, { ...options, markerId: 'x -->' }), /marker id/);
});

for (const action of ['created', 'updated', 'unchanged']) {
  test(`trusted notification step updates ${action} draft descriptions, not comments`, async () => {
    const workflow = fs.readFileSync(path.join(__dirname, '..', 'pr-docs-check.md'), 'utf8');
    const step = workflow.split('- name: Notify source author on docs pull request')[1].split(/\n(?:jobs:|pre-agent-steps:)/)[0];
    const script = step.split('script: |\n')[1].split('\n').map(line => line.replace(/^ {14}/, '')).join('\n');
    const run = new Function('github', 'core', 'require', `return (async () => {${script}\n})();`);
    const saved = { ...process.env };
    try {
      process.env.PR_DOCS_CHECK_SOURCE_REPOSITORY = 'dotnet/aspnetcore';
      process.env.PR_DOCS_CHECK_DOCS_REPOSITORY = 'dotnet/AspNetCore.Docs';
      process.env.PR_DOCS_CHECK_MARKER_ID = 'aspnetcore-pr-docs-check';
      process.env.EXPECTED_SOURCE_PR_NUMBER = '42';
      process.env.SOURCE_AUTHOR = 'contributor';
      process.env.CANONICAL_OUTCOME_PATH = 'outcome.json';
      const outcome = { render_kind: 'drafted', docs_pr_number: 9, docs_pr_action: action };
      const metadata = {
        number: 9,
        state: 'open',
        draft: true,
        body: 'Human description without the original source marker\n',
        title: 'Human editorial title',
        user: { login: 'aspnetcore-docs-bot[bot]' },
        base: { ref: 'main', repo: { full_name: 'dotnet/AspNetCore.Docs' } },
        head: { ref: 'docs/aspnetcore-pr-42', repo: { full_name: 'dotnet/AspNetCore.Docs.Automation' } },
        labels: [],
      };
      const updates = [];
      const comments = [];
      const github = {
        paginate: async () => [],
        rest: {
          pulls: {
            get: async () => ({ data: { ...metadata, body: `${metadata.body}\nLatest human edit` } }),
            update: async request => updates.push(request),
          },
          issues: {
            createComment: async request => comments.push(request),
            updateComment: async request => comments.push(request),
          },
        },
      };
      const mockRequire = name => name === 'fs'
        ? { readFileSync: file => JSON.stringify(file === 'outcome.json' ? outcome : metadata) }
        : { authorBody };
      await run(github, {}, mockRequire);
      assert.equal(updates.length, 1, `${action} must update the description`);
      assert.equal(comments.length, 0, `${action} must not add an author comment`);
      assert.ok(updates[0].body.includes('@contributor'));
      assert.ok(updates[0].body.startsWith(metadata.body));
      assert.ok(updates[0].body.includes('Latest human edit'));
      metadata.body = updates[0].body;
      github.rest.pulls.get = async () => ({ data: metadata });
      await run(github, {}, mockRequire);
      assert.equal(updates.length, 1, `${action} repeated attribution must not write again`);
      github.rest.pulls.get = async () => ({
        data: { ...metadata, title: 'Another human title', labels: [{ name: 'editorial' }] },
      });
      await run(github, {}, mockRequire);
      assert.equal(updates.length, 1, `${action} title and label edits must not govern refresh`);
      github.rest.pulls.get = async () => ({ data: { ...metadata, body: null } });
      await run(github, {}, mockRequire);
      assert.equal(updates.length, 2, `${action} an emptied body must still accept managed attribution`);
      assert.ok(updates[1].body.includes('@contributor'));
      github.rest.pulls.get = async () => ({ data: { ...metadata, draft: false } });
      await assert.rejects(run(github, {}, mockRequire), /identity changed after outcome validation/);
      assert.equal(updates.length, 2, `${action} changed PR identity must not be mutated`);
      process.env.SOURCE_AUTHOR = '';
      github.rest.pulls.get = async () => assert.fail('Bot authors must not read or mutate the docs PR');
      await run(github, {}, mockRequire);
      assert.equal(updates.length, 2);
    } finally {
      process.env = saved;
    }
  });
}

function publishOutcomeScript() {
  const workflow = fs.readFileSync(path.join(__dirname, '..', 'pr-docs-check.md'), 'utf8');
  const step = workflow.split('- name: Publish trusted source outcome')[1].split('- name: Notify source author on docs pull request')[0];
  const script = step.split('script: |\n')[1].split('\n').map(line => line.replace(/^ {14}/, '')).join('\n');
  return new Function('github', 'core', 'require', `return (async () => {${script}\n})();`);
}

for (const [name, outcome, accepted] of [
  ['accepted', { allow_comment: true, render_kind: 'skipped', source_pr_number: 42, summary: 'No docs.', surfaces: [] }, true],
  ['rejected', { allow_comment: false, render_kind: 'invalid', source_pr_number: 42, diagnostic: 'bad' }, false],
]) {
  test(`${name} outcomes ${accepted ? 'carry' : 'omit'} the managed marker and only minimize workflow comments`, async () => {
    const marker = '<!-- aspnetcore-pr-docs-check -->';
    const saved = { ...process.env };
    try {
      Object.assign(process.env, {
        PR_DOCS_CHECK_MARKER_ID: 'aspnetcore-pr-docs-check',
        PR_DOCS_CHECK_SOURCE_REPOSITORY: 'dotnet/aspnetcore',
        GITHUB_REPOSITORY: 'dotnet/aspnetcore',
        EXPECTED_SOURCE_PR_NUMBER: '42',
        CANONICAL_OUTCOME_PATH: 'outcome.json',
      });
      const created = [];
      const minimized = [];
      const failures = [];
      const github = {
        paginate: async () => [
          { id: 1, node_id: 'bot', user: { login: 'github-actions[bot]' }, body: `${marker}\nold` },
          { id: 2, node_id: 'human', user: { login: 'someone' }, body: `quoting ${marker}` },
        ],
        graphql: async (_, { id }) => minimized.push(id),
        rest: {
          pulls: { get: async () => ({ data: { user: { type: 'User', login: 'contributor' } } }) },
          issues: { listComments: () => {}, createComment: async request => created.push(request.body) },
        },
      };
      const core = { setFailed: message => failures.push(message), setOutput: () => {}, warning: () => {} };
      await publishOutcomeScript()(github, core, name => name === 'fs' ? { readFileSync: () => JSON.stringify(outcome) } : require(name));
      assert.equal(created.length, 1);
      assert.equal(created[0].includes(marker), accepted);
      assert.deepEqual(minimized, accepted ? ['bot'] : []);
      assert.equal(failures.length, accepted ? 0 : 1);
    } finally {
      process.env = saved;
    }
  });
}
