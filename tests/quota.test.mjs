import test from 'node:test';
import assert from 'node:assert/strict';
import { homedir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { queryAccounts, authorizeAccount } from '../OpenDesignWidget-data.mjs';

// Use the installed plugin's real account and quota parsers with synthetic
// credentials, a synthetic ledger and a fake network transport only.
const lib = join(process.env.DSH_HOME || join(homedir(), '.dsh'),
  'profiles', 'desktop', 'node_modules', 'dsh-cost-meter', 'lib');
const load = name => import(pathToFileURL(join(lib, name + '.js')));
const sdk = { ...await load('opendesign'), ...await load('query-accounts'), ...await load('net') };
const source = 'codingPlans.opendesign';
const work = 'account-work', home = 'account-home';
const config = {
  codingPlans: { opendesign: { enabled: true, workspaceId: 'last-login' } },
  queryAccounts: { [source]: {
    selected: work, displayed: ['default'],
    accounts: [{ id: work, label: '工作' }, { id: home, label: '个人' }],
  } },
};
const ref = id => sdk.queryAccountTarget(config, source + '@' + id, () => 'OPENDESIGN_CONTROL_KEY').ref;
const refs = new Map([[ref('default'), 'mock-one'], [ref(work), 'mock-two'], [ref(home), 'user=mock-three']]);
const base = 'https://amr-api.open-design.ai/api/v1/workspaces';
function usage(seconds, used) {
  return { policyId: String(seconds), durationSeconds: seconds, usedCredits: String(used),
    remainingCredits: String(1000 - used), limitCredits: '1000', resetsAt: '2030-01-01T00:00:00Z' };
}
const response = data => new Response(JSON.stringify(data));
const plan = { eligible: true, windows: [usage(18000, 149), usage(604800, 50)] };

const pending = { id: home, label: '个人', code: 'credential' };
function loginFixture() {
  const state = { config: structuredClone(config), refs: new Map(refs) };
  state.refs.delete(ref(home));
  const writes = [], opens = [];
  const runtime = { snapshot: async () => state, sdk: {
    ...sdk,
    startOpenDesignDeviceAuthorization: async () => ({ url: 'https://open-design.ai/cloud/cli/activate?deviceId=demo' }),
    openAuthorizationPage: url => opens.push(url),
    waitOpenDesignDeviceAuthorization: async () => ({ controlKey: 'fake-control-key', runtimeKey: 'never-store' }),
    fetchWithRetry: async (url, init) => {
      assert.equal(url, 'https://amr-api.open-design.ai/api/v1/me');
      assert.equal(init.redirect, 'error');
      return response({ email: 'personal@example.com', balanceUsd: 'unused' });
    },
    credentialRef: value => value,
    Context: class {},
    LocalCredentialProvider: class {
      async reconcileFromDisk() {}
      async set(name, value) {
        await this.reconcileFromDisk();
        writes.push([name, value]);
      }
    },
  } };
  return { runtime, state, writes, opens };
}
const login = (fx, verify = () => true, account = pending) =>
  authorizeAccount(account, fx.runtime, verify, AbortSignal.timeout(5000));

test('authorization targets the clicked row even if DSH selects another row and changes selection mid-login', async () => {
  const fx = loginFixture();
  const result = await login(fx, email => {
    assert.equal(email, 'personal@example.com');
    fx.state.config.queryAccounts[source].selected = 'default';
    return true;
  });
  assert.equal(fx.opens.length, 1);
  assert.deepEqual(fx.writes, [[ref(home), 'fake-control-key']]);
  assert.deepEqual(result, { code: 'authorized' });
});

test('denied, expired, cancelled and conflicting logins write nothing', async () => {
  for (const code of ['denied', 'expired', 'timeout', 'cancelled']) {
    const fx = loginFixture();
    fx.runtime.sdk.waitOpenDesignDeviceAuthorization = async () => { throw { code }; };
    assert.equal((await login(fx)).code, code);
    assert.equal(fx.writes.length, 0);
  }
  for (const change of ['remove', 'rename', 'replace', 'cancel', 'locked']) {
    const fx = loginFixture();
    const result = await login(fx, () => {
      if (change === 'remove') fx.state.config.queryAccounts[source].accounts.pop();
      if (change === 'rename') fx.state.config.queryAccounts[source].accounts[1].label = '其他';
      if (change === 'replace') fx.state.refs.set(ref(home), 'newer');
      if (change === 'locked') fx.runtime.sdk.LocalCredentialProvider.prototype.reconcileFromDisk = async () => {
        fx.state.refs.set(ref(home), 'changed-during-lock');
      };
      return change !== 'cancel';
    });
    assert.equal(result.code, change === 'cancel' ? 'cancelled' : 'changed');
    assert.equal(fx.writes.length, 0);
  }
});

test('invalid or already authorized target cannot start device authorization', async () => {
  const fx = loginFixture();
  for (const account of [{ ...pending, id: 'unknown-slot' }, { ...pending, id: work, label: '工作' },
    { ...pending, id: 'default', label: '默认账号' }, { ...pending, code: 'unavailable' }]) {
    assert.equal((await login(fx, undefined, account)).code, 'changed');
  }
  assert.equal(fx.opens.length, 0);
  assert.equal(fx.writes.length, 0);
});
function run(fetchWithRetry, view, cfg = config, keys = refs) {
  return queryAccounts(cfg, keys, { ...sdk, fetchWithRetry: (url, init) => {
    if (url === 'https://amr-api.open-design.ai/api/v1/me') {
      const user = { 'Bearer mock-one': 'default', 'Bearer mock-two': work, 'user=mock-three': home }[init.headers.authorization || init.headers.cookie];
      return response({ email: user + '@example.com', name: 'private', balanceUsd: '123456' });
    }
    return fetchWithRetry(url, init);
  } }, view, {});
}

test('single default uses configured workspace, reports remaining quota, no wallet', async () => {
  const requests = [];
  const result = await run(async (url, init) => {
    requests.push([url, init.method, init.redirect, init.headers['x-vela-workspace-id']]);
    return response({ codingPlan: plan, balanceUsd: '123456' });
  }, 'dsh', { codingPlans: config.codingPlans });
  assert.deepEqual(requests, [[base + '/last-login/billing/preflight', 'GET', 'error', 'last-login']]);
  assert.equal(result.rows[0].fiveHour.percent, 85.1);
  assert.equal(result.rows[0].weekly.percent, 95);
  assert.equal(result.rows[0].weekly.resetsAt, '2030-01-01T00:00:00.000Z');
  assert.equal(result.rows[0].email, 'default@example.com');
  assert.doesNotMatch(JSON.stringify(result), /123456|mock-|balance|last-login|private/);
});

test('multi-account workspace isolation, independent cookies, visibility and single-account selection', async () => {
  for (const [view, ids] of [['dsh', ['default', work]], ['all', ['default', work, home]],
    [home, [home]], ['default', ['default']], ['deleted-id', ['default', work]]]) {
    const requests = [];
    const result = await run(async (url, { headers }) => {
      const id = { 'Bearer mock-one': 'default', 'Bearer mock-two': work, 'user=mock-three': home }[headers.authorization || headers.cookie];
      requests.push([id, url, headers['x-vela-workspace-id']]);
      if (url.endsWith('/current')) return response({ activeWorkspaceId: id });
      return response({ ...plan, workspaceId: id, windows: [usage(18000, id === work ? 1000 : 0)] });
    }, view);
    assert.deepEqual(result.rows.map(r => r.id), ids);
    assert.equal(requests.length, 2 * ids.length);
    for (const row of result.rows) {
      const id = row.id, route = id === home ? 'coding-plan-usage' : 'preflight';
      assert.deepEqual(requests.filter(r => r[0] === id), [
        [id, base + '/current', undefined], [id, base + '/' + id + '/billing/' + route, id],
      ]);
      assert.equal(row.fiveHour.percent, id === work ? 0 : 100);
      assert.equal(row.email, id + '@example.com');
      assert.equal(result.accounts.find(account => account.id === id).email, row.email);
      assert.equal(row.weekly, null);
    }
    if (view === 'deleted-id') assert.equal(result.view, 'dsh');
  }
});

test('profile failure or malformed email falls back to the DSH label without affecting quota', async () => {
  for (const profile of [null, { email: 'malformed' }, { email: 'name@example.com\nsecond' }]) {
    const mock = async url => {
      if (url.endsWith('/me')) {
        if (!profile) throw Error('offline');
        return response(profile);
      }
      return response(url.endsWith('/current') ? { workspaceId: 'work' } : plan);
    };
    const result = await queryAccounts(config, refs, { ...sdk, fetchWithRetry: mock }, work, {});
    assert.equal(result.rows[0].label, '工作');
    assert.equal(result.rows[0].email, null);
    assert.equal(result.rows[0].weekly.percent, 95);
  }
});

test('missing credential or unauthorized account cannot borrow another account’s data', async () => {
  const keys = new Map(refs);
  keys.delete(ref(home));
  const result = await run(async (url, { headers }) => {
    if (headers.authorization === 'Bearer mock-two') return new Response('secret server error', { status: 403 });
    return url.endsWith('/current') ? response({ workspaceId: 'default' }) : response(plan);
  }, 'all', config, keys);
  assert.equal(result.rows[0].weekly.percent, 95);
  assert.equal(result.rows[1].code, 'unauthorized');
  assert.equal(result.rows[2].code, 'credential');
  assert.doesNotMatch(JSON.stringify(result), /secret|mock-/);
});

test('no subscription, workspace conflict and malformed workspace are never shown as 100% available', async () => {
  for (const [payload, code] of [[{ eligible: false, windows: [] }, 'no_subscription'],
    [{ ...plan, workspaceId: 'different' }, 'workspace'], [{ codingPlan: { ...plan, workspaceId: 'other' } }, 'workspace']]) {
    const result = await run(async url => response(url.endsWith('/current') ? { activeWorkspaceId: 'one' } : payload), work);
    assert.equal(result.rows[0].code, code);
    assert.equal(result.rows[0].fiveHour, undefined);
  }
  let calls = 0;
  const bad = await run(async () => { calls++; return response({ workspaceId: '../unsafe' }); }, work);
  assert.equal(bad.rows[0].code, 'workspace');
  assert.equal(calls, 1);
});
