import { readFile } from 'node:fs/promises';
import { dirname, join } from 'node:path';
import { pathToFileURL } from 'node:url';

const source = 'codingPlans.opendesign';
const api = 'https://amr-api.open-design.ai/api/v1/workspaces';
const keyNames = ['OPENDESIGN_CONTROL_KEY', 'VELA_CONTROL_KEY', 'OPENDESIGN_COOKIE'];
const failures = {
  dependencies: '需要 DeepSeek Harness 和 dsh-cost-meter 插件',
  settings: '请在 DSH 的费用设置中启用 OpenDesign',
  credential: '此账号尚未授权',
  workspace: '请在 DSH 中确认此账号的工作区',
  unauthorized: '授权失效或权限不足',
  changed: '账号或授权已变化，请刷新后重试',
  browser: '浏览器未打开，请重新授权',
  denied: '浏览器拒绝了授权，可重新尝试',
  cancelled: '已取消授权',
  expired: '授权已过期，请重新授权',
  timeout: '等待授权超时，请重试',
  login: '授权失败，请检查网络后重试',
  save: '未能保存授权，请检查 DSH 凭据库',
  no_subscription: '当前工作区没有生效的套餐',
  unsupported: '套餐没有 5 小时或 7 天额度',
  unavailable: '刷新失败，请检查网络后重试',
};

function fail(code) { return { code, message: failures[code] }; }
function loadModule(path) { return import(pathToFileURL(path).href); }

function profileEmail(value) {
  const email = typeof value === 'string' ? value.trim() : '';
  return email.length <= 254 && /^[^\s@\x00-\x1f\x7f]+@[^\s@\x00-\x1f\x7f]+$/.test(email) ? email : null;
}

function available(value) {
  if (!Number.isFinite(value?.percent) || value.percent < 0 || value.percent > 100) return null;
  return {
    percent: Math.round((100 - value.percent) * 1000) / 1000,
    resetsAt: Number.isFinite(Date.parse(value.resetsAt)) ? value.resetsAt : null,
  };
}

async function queryAccount(key, configuredWorkspace, sdk, signal) {
  const auth = sdk.normalizeOpenDesignCredential(key);
  if (!auth) return fail('credential');
  const get = async (url, workspace, requestSignal = signal) => {
    const headers = { accept: 'application/json', ...auth };
    if (workspace) headers['x-vela-workspace-id'] = workspace;
    const response = await sdk.fetchWithRetry(url, {
      method: 'GET', headers, redirect: 'error', signal: requestSignal,
    }, { attempts: 2 });
    if (!response.ok) {
      await response.body?.cancel?.().catch(() => {});
      return { error: fail([401, 403].includes(response.status) ? 'unauthorized' : 'unavailable') };
    }
    return { data: await sdk.readJsonBounded(response, 256 * 1024, { signal: requestSignal }) };
  };

  // Both requests use this slot's credentials. A slow or unavailable profile
  // must not turn a successful quota read into a failure.
  const emailRequest = get('https://amr-api.open-design.ai/api/v1/me', null,
    AbortSignal.any([signal, AbortSignal.timeout(5000)]))
    .then(({ data }) => profileEmail(data?.email)).catch(() => null);
  const result = await queryPlan(configuredWorkspace, sdk, get, !!auth.cookie).catch(() => fail('unavailable'));
  return { ...result, email: await emailRequest };
}

// Use the plugin's validated plan parser without querying the wallet endpoint.
async function queryPlan(configuredWorkspace, sdk, get, usingCookie) {
  // DSH 1.9.118 stores a single shared workspaceId, updated on every login.
  // Never reuse that ID across named accounts, even in single-account view.
  let workspace = sdk.normalizeOpenDesignWorkspace(configuredWorkspace);
  if (workspace === null) return fail('workspace');
  if (!workspace) {
    const current = await get(api + '/current');
    if (current.error) return current.error;
    workspace = sdk.normalizeOpenDesignWorkspace(current.data?.activeWorkspaceId || current.data?.workspaceId);
    if (!workspace) return fail('workspace');
  }
  const route = usingCookie ? 'coding-plan-usage' : 'preflight';
  const result = await get(api + '/' + encodeURIComponent(workspace) + '/billing/' + route, workspace);
  if (result.error) return result.error;
  const payload = result.data;
  // A scoped preflight may omit the outer ID. Never replace a conflicting ID.
  if (!usingCookie && payload && payload.workspaceId === undefined) payload.workspaceId = workspace;
  const windows = sdk.parseOpenDesignUsage(payload, workspace);
  if (!windows) return fail('workspace');
  if (!Object.keys(windows).length) return fail('no_subscription');
  const fiveHour = available(windows.fiveHour), weekly = available(windows.weekly);
  if (!fiveHour && !weekly) return fail('unsupported');
  return { fiveHour, weekly, fetchedAt: Date.now() };
}

export async function queryAccounts(config, refs, sdk, view = 'dsh', env = process.env) {
  const plan = config?.codingPlans?.opendesign;
  if (plan?.enabled !== true) return fail('settings');
  const group = sdk.normalizeQueryAccounts(config.queryAccounts)[source];
  const selected = group?.selected ?? 'default';
  const accounts = [{ id: 'default', label: '默认账号' }, ...(group?.accounts ?? [])];
  const defaultKey = keyNames.map(name => refs.get(name)).find(value => typeof value === 'string' && value.trim())
    ?? keyNames.map(name => env[name]).find(value => value?.trim());
  if (!defaultKey && selected !== 'default' && !group?.displayed?.includes('default')) accounts.shift();
  if (view !== 'all' && !accounts.some(account => account.id === view)) view = 'dsh';
  const targets = accounts.filter(({ id }) => view === 'dsh'
    ? id === selected || !group?.displayed || group.displayed.includes(id)
    : view === 'all' || view === id);

  const signal = AbortSignal.timeout(18000);
  const rows = new Array(targets.length);
  let next = 0;
  async function run() {
    while (next < targets.length) {
      const index = next++, account = targets[index];
      let result;
      try {
        const target = sdk.queryAccountTarget(config, source + '@' + account.id, () => keyNames[0]);
        const key = target?.id === 'default' ? defaultKey : target && refs.get(target.ref);
        const workspace = group?.accounts.length ? '' : plan.workspaceId ?? '';
        result = key ? await queryAccount(key, workspace, sdk, signal) : fail('credential');
      } catch { result = fail('unavailable'); }
      if (result.email) account.email = result.email;
      rows[index] = { ...account, ...result };
    }
  }
  await Promise.all(Array.from({ length: Math.min(4, targets.length) }, run));
  return { accounts, rows, view };
}

async function loadRuntime(login = false) {
  const root = join(dirname(process.execPath), 'resources', 'app.asar', 'dsh', 'node_modules', '@deepseek-ai');
  let home, parseCredentialsDocument, sdk;
  try {
    const paths = await loadModule(join(root, 'dsh-home-paths', 'lib', 'index.js'));
    home = paths.resolveDshHome();
    ({ parseCredentialsDocument } = await loadModule(join(root, 'dsh-credentials-local', 'lib', 'index.js')));
    const plugin = join(home, 'profiles', 'desktop', 'node_modules', 'dsh-cost-meter', 'lib');
    sdk = {
      ...await loadModule(join(plugin, 'opendesign.js')),
      ...await loadModule(join(plugin, 'query-accounts.js')),
      ...await loadModule(join(plugin, 'net.js')),
    };
    if (login) Object.assign(sdk,
      await loadModule(join(plugin, 'opendesign-login.js')),
      await loadModule(join(root, 'dsh-credentials-local', 'lib', 'index.js')),
      await loadModule(join(root, 'dsh-credentials', 'lib', 'index.js')),
      await loadModule(join(root, 'cordis', 'lib', 'index.js')));
  } catch { return fail('dependencies'); }
  const file = join(home, '.credentials.yaml');
  return { sdk, file, snapshot: () => readState(home, file, parseCredentialsDocument) };
}

async function readState(home, file, parseCredentialsDocument) {
  let config;
  try {
    const ledger = await readFile(join(home, 'storages', 'cost-meter', 'ledger.json'), 'utf8');
    config = JSON.parse(ledger).config;
  } catch (error) { return fail(error.code === 'ENOENT' ? 'settings' : 'unavailable'); }
  if (config?.codingPlans?.opendesign?.enabled !== true) return fail('settings');
  let refs = new Map();
  try {
    refs = parseCredentialsDocument(await readFile(file, 'utf8'), file).refs;
  } catch (error) { if (error.code !== 'ENOENT') return fail('save'); }
  return { config, refs };
}

async function readQuota() {
  const runtime = await loadRuntime();
  if (runtime.code) return runtime;
  const state = await runtime.snapshot();
  if (state.code) return state;
  return queryAccounts(state.config, state.refs, runtime.sdk, process.env.OPENDESIGN_WIDGET_VIEW);
}

function slotFor(account, state, sdk) {
  if (state.code || !state.config?.codingPlans?.opendesign?.enabled) return null;
  const group = sdk.normalizeQueryAccounts(state.config.queryAccounts)[source];
  const label = account.id === 'default' ? '默认账号' : group?.accounts.find(row => row.id === account.id)?.label;
  if (!label || label !== account.label) return null;
  const target = sdk.queryAccountTarget(state.config, source + '@' + account.id, () => keyNames[0]);
  if (!target || target.id !== account.id) return null;
  const names = account.id === 'default' ? keyNames : [target.ref];
  return { ref: target.ref, values: names.map(name => state.refs.get(name)) };
}

// The desktop provider locks the document and reloads it inside set(). Check
// the clicked account again under that lock before it patches the one ref.
export async function saveAuthorization(sdk, file, ref, key, check) {
  class CheckedProvider extends sdk.LocalCredentialProvider {
    async reconcileFromDisk() {
      await super.reconcileFromDisk();
      await check();
    }
  }
  const provider = new CheckedProvider(new sdk.Context(), { path: file, watch: false });
  await provider.set(sdk.credentialRef(ref), key);
}

export async function authorizeAccount(account, runtime, verify, signal) {
  const { sdk, snapshot, file } = runtime;
  const original = slotFor(account, await snapshot(), sdk);
  if (!original || !['credential', 'unauthorized'].includes(account.code)) return fail('changed');
  if (account.code === 'credential' && original.values.some(value => sdk.normalizeOpenDesignCredential(value)))
    return fail('changed');
  const check = async () => {
    const slot = slotFor(account, await snapshot(), sdk);
    signal.throwIfAborted();
    if (!slot || slot.ref !== original.ref || slot.values.some((value, i) => value !== original.values[i]))
      throw new Error('changed');
  };
  let key;
  try {
    const device = await sdk.startOpenDesignDeviceAuthorization('zh', { signal, host: 'OpenDesignWidget' });
    if (!sdk.openAuthorizationPage(device.url)) return fail('browser');
    ({ controlKey: key } = await sdk.waitOpenDesignDeviceAuthorization(device, 'zh', { signal }));
  } catch (error) {
    return fail(['denied', 'expired', 'timeout', 'cancelled'].includes(error?.code) ? error.code : 'login');
  }
  // Keep the control key in this process. Only a validated email goes to the
  // desktop for an account mismatch or duplicate check.
  let email = null;
  try {
    const deadline = AbortSignal.any([signal, AbortSignal.timeout(6500)]);
    const response = await sdk.fetchWithRetry('https://amr-api.open-design.ai/api/v1/me', {
      method: 'GET', headers: { accept: 'application/json', authorization: 'Bearer ' + key },
      redirect: 'error', signal: deadline,
    }, { attempts: 2 });
    if (response.ok) email = profileEmail((await sdk.readJsonBounded(response, 65536, { signal: deadline }))?.email);
    else await response.body?.cancel?.();
  } catch { /* The UI asks before saving when identity could not be verified. */ }
  if (signal.aborted || !await verify(email)) return fail('cancelled');
  try {
    await check();
    await saveAuthorization(sdk, file, original.ref, key, check);
    return { code: 'authorized' };
  } catch (error) { return fail(error.message === 'changed' ? 'changed' : 'save'); }
}

// One request per child process. Only the authorization worker reads approval
// from stdin, and opening the floating window never starts a login.
export async function runLogin(lines) {
  const send = value => process.stdout.write(JSON.stringify(value) + '\n');
  try {
    const account = JSON.parse((await lines.next()).value);
    const runtime = await loadRuntime(true);
    if (runtime.code) { send(runtime); return; }
    const verify = async email => {
      send({ code: 'verify', email });
      return (await lines.next()).value === 'save';
    };
    send(await authorizeAccount(account, runtime, verify, AbortSignal.timeout(360000)));
  } catch { send(fail('login')); }
}

// Embedded in the WinForms executable and sent to Electron over stdin.
if (process.argv[1] === '-' || import.meta.main) {
  try { process.stdout.write(JSON.stringify(await readQuota())); }
  catch { process.stdout.write(JSON.stringify(fail('unavailable'))); }
}
