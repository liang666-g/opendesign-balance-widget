using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Json = System.Collections.Generic.Dictionary<string, object>;

// Keep authorization material out of view models, settings, arguments and logs.
internal sealed class OpenDesignClient : IDisposable
{
    private const string Api = "https://amr-api.open-design.ai/api/v1/";
    private const string Devices = "cli/device-authorizations";
    private readonly string path;
    private readonly HttpClient http;
    private readonly Action<string> open;
    private readonly object storeLock = new object();

    internal OpenDesignClient(string file, HttpMessageHandler handler = null, Action<string> browser = null)
    {
        path = file;
        http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) {
            BaseAddress = new Uri(Api), MaxResponseContentBufferSize = 256 * 1024, Timeout = TimeSpan.FromSeconds(12)
        };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        http.DefaultRequestHeaders.UserAgent.ParseAdd("OpenDesignWidget/2.0");
        open = browser ?? OpenBrowser;
    }

    public void Dispose() { http.Dispose(); }

    private static void OpenBrowser(string url)
    {
        using (Process browser = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })) { }
    }

    private sealed class Slot
    {
        public string Id { get; set; }
        public string UserId { get; set; }
        public string Email { get; set; }
        public string Key { get; set; }
    }

    private static bool ValidKey(string key)
    {
        return key != null && Regex.IsMatch(key, @"\Avela_ctrl_[!-~]{6,4086}\z");
    }

    private static bool ValidEmail(string email)
    {
        return email != null && email.Length <= 254 && Regex.IsMatch(email, @"\A[^\s@\p{C}]+@[^\s@\p{C}]+\z");
    }

    private List<Slot> ReadAccounts()
    {
        lock (storeLock)
        {
            byte[] encrypted;
            try { encrypted = File.ReadAllBytes(path); }
            catch (FileNotFoundException) { return new List<Slot>(); }
            catch (DirectoryNotFoundException) { return new List<Slot>(); }
            byte[] bytes = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try
            {
                var accounts = new JavaScriptSerializer().Deserialize<List<Slot>>(Encoding.UTF8.GetString(bytes));
                var ids = new HashSet<string>();
                var users = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (accounts == null) throw new InvalidDataException();
                foreach (var a in accounts)
                    if (a == null || !Regex.IsMatch(a.Id ?? "", @"\A[0-9a-f]{32}\z") || !ids.Add(a.Id) ||
                        !ValidKey(a.Key) || !ValidEmail(a.Email) || !users.Add(a.Email)) throw new InvalidDataException();
                return accounts;
            }
            finally { Array.Clear(bytes, 0, bytes.Length); }
        }
    }

    private void WriteAccounts(List<Slot> accounts)
    {
        if (accounts.Count == 0) { File.Delete(path); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        byte[] bytes = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(accounts));
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }
        finally
        {
            Array.Clear(bytes, 0, bytes.Length);
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    internal void Remove(string id)
    {
        lock (storeLock)
        {
            var slots = ReadAccounts();
            if (slots.RemoveAll(a => a.Id == id) == 1) WriteAccounts(slots);
        }
    }

    private static object Field(Json data, string name)
    {
        object value;
        return data != null && data.TryGetValue(name, out value) ? value : null;
    }

    private static string Str(Json data, string name) { return Field(data, name) as string ?? ""; }

    private sealed class Failure : Exception
    {
        internal readonly string Code;
        internal Failure(string code, string message) : base(message) { Code = code; }
    }

    private static QuotaReply Error(string code, string message) { return new QuotaReply { code = code, message = message }; }

    private async Task<Json> Request(string route, CancellationToken token, string key = null,
        string workspace = null, object body = null, bool polling = false)
    {
        using (var req = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, route))
        {
            if (body != null) req.Content = new StringContent(new JavaScriptSerializer().Serialize(body), Encoding.UTF8, "application/json");
            if (key != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            if (workspace != null) req.Headers.Add("x-vela-workspace-id", workspace);
            using (var res = await http.SendAsync(req, token).ConfigureAwait(false))
            {
                int status = (int)res.StatusCode;
                if (status >= 300 && status < 400) throw new InvalidDataException();
                if (key != null && (status == 401 || status == 403))
                    throw new Failure("unauthorized", "授权失效或权限不足，请重新授权");
                if (polling && (status == 401 || status == 404 || status == 410))
                    throw new Failure("expired", "授权已过期，请重试");
                if (status == 429) throw new Failure("unavailable", "请求频繁，请稍后再试");
                if (!polling || status >= 500) res.EnsureSuccessStatusCode();
                string json = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (polling && status == 202 && String.IsNullOrWhiteSpace(json)) return new Json();
                var data = new JavaScriptSerializer { RecursionLimit = 48 }.DeserializeObject(json) as Json;
                if (data == null) throw new InvalidDataException();
                if (polling)
                {
                    string state = Str(data, "status").ToLowerInvariant();
                    if (state == "expired") throw new Failure("expired", "授权已过期，请重试");
                    if (state == "denied" || state == "rejected" || status == 403)
                        throw new Failure("denied", "授权被拒绝，请在官网确认后重试");
                    if (state == "canceled" || state == "cancelled") throw new Failure("cancelled", "已取消授权");
                    if (!res.IsSuccessStatusCode || state == "pending") return new Json();
                }
                return data;
            }
        }
    }

    private async Task<string> DeviceLogin(CancellationToken token)
    {
        var device = await Request(Devices, token, body: new { cliVersion = "0.0.33", host = "OpenDesignWidget", profile = "prod" });
        string id = Str(device, "deviceId"), secret = Str(device, "deviceSecret"), code = Str(device, "userCode");
        if (id == "." || id == ".." || !Regex.IsMatch(id, @"\A[A-Za-z0-9._-]{1,128}\z") ||
            !Regex.IsMatch(secret, @"\A[A-Za-z0-9._-]{1,256}\z") || !Regex.IsMatch(code, @"\A[A-Za-z0-9]{4,16}\z") ||
            !Str(device, "activationUrl").StartsWith("https://open-design.ai/", StringComparison.Ordinal))
            throw new Failure("invalid", "官网返回的授权信息无效");
        DateTimeOffset expires;
        TimeSpan budget = TimeSpan.FromMinutes(5);
        if (DateTimeOffset.TryParse(Str(device, "expiresAt"), CultureInfo.InvariantCulture, DateTimeStyles.None, out expires))
        {
            TimeSpan remaining = expires - DateTimeOffset.UtcNow;
            if (remaining < budget) budget = remaining;
        }
        if (budget <= TimeSpan.Zero) throw new Failure("expired", "授权已过期，请重试");
        int interval = Field(device, "pollIntervalSeconds") is int ? (int)device["pollIntervalSeconds"] : 2;
        interval = Math.Max(1, Math.Min(15, interval));
        token.ThrowIfCancellationRequested();
        // Only validated public device fields go to a fixed HTTPS page.
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            deadline.CancelAfter(budget);
            try { open("https://open-design.ai/cloud/cli/activate?deviceId=" + id + "&userCode=" + code); }
            catch { throw new Failure("browser", "无法打开默认浏览器，请检查设置"); }
            int failures = 0;
            while (true)
            {
                await Task.Delay(interval * 1000, deadline.Token).ConfigureAwait(false);
                Json result;
                try
                {
                    result = await Request(Devices + "/" + id + "/token", deadline.Token,
                        body: new { deviceSecret = secret }, polling: true).ConfigureAwait(false);
                    failures = 0;
                }
                catch (HttpRequestException) { if (++failures >= 3) throw; else continue; }
                deadline.Token.ThrowIfCancellationRequested();
                string key = Str(result, "controlKey");
                if (ValidKey(key)) return key;
                if (key.Length > 0 || Str(result, "status") == "approved") throw new Failure("invalid", "官网未返回有效授权，请重试");
            }
        }
    }

    internal static QuotaSnapshot NewAccount()
    {
        return new QuotaSnapshot { id = "new", label = "登录 OpenDesign", code = "credential", message = "在官网授权后查看剩余额度" };
    }

    internal async Task<QuotaReply> AuthorizeAsync(QuotaSnapshot target, Func<string, bool> confirm, CancellationToken token)
    {
        string email, uid, key;
        try
        {
            key = await DeviceLogin(token);
            var me = await Request("me", token, key);
            email = Str(me, "email").Trim();
            uid = Str(me, "id");
            if (!ValidEmail(email)) return Error("identity", "未能确认官网邮箱，请重新登录");
        }
        catch (Failure e) { return Error(e.Code, e.Message); }
        catch (OperationCanceledException) { return Error("timeout", "等待授权超时，请重试"); }
        catch { return Error("login", "授权失败，请检查网络后重试"); }

        try
        {
            lock (storeLock)
            {
                token.ThrowIfCancellationRequested();
                var slots = ReadAccounts();
                var prior = slots.Find(a => a.Id == target.id);
                if (target.id != "new" && (prior == null || (!String.IsNullOrEmpty(prior.UserId)
                    ? uid != prior.UserId : !String.Equals(prior.Email, email, StringComparison.OrdinalIgnoreCase))))
                    return Error("mismatch", "账号不匹配，请先在官网切换账号");
                if (slots.Exists(a => a != prior && ((uid != "" && a.UserId == uid) ||
                    String.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase))))
                    return Error("duplicate", "账号已添加，请先在官网切换账号");
                if (!confirm(email)) return Error("cancelled", "已取消授权");
                token.ThrowIfCancellationRequested();
                var entry = prior ?? new Slot { Id = Guid.NewGuid().ToString("N") };
                entry.UserId = uid;
                entry.Email = email;
                entry.Key = key;
                if (prior == null) slots.Add(entry);
                WriteAccounts(slots);
                return new QuotaReply { code = "authorized" };
            }
        }
        catch (OperationCanceledException) { return Error("cancelled", "已取消授权"); }
        catch { return Error("save", "无法保存授权，请检查本机账号文件"); }
    }

    internal async Task<QuotaReply> FetchAsync(string view, CancellationToken token)
    {
        List<Slot> slots;
        try { slots = ReadAccounts(); }
        catch { return Error("store", "无法读取账号文件，请检查 Windows 用户"); }
        if (slots.Count == 0)
            return new QuotaReply { view = "all", accounts = new AccountInfo[0], rows = new[] { NewAccount() } };
        if (!slots.Exists(a => a.Id == view)) view = "all";
        var accounts = slots.Select(a => new AccountInfo { id = a.Id, email = a.Email }).ToArray();
        using (var gate = new SemaphoreSlim(4))
        {
            var tasks = slots.Where(a => view == "all" || a.Id == view).Select(async a => {
                await gate.WaitAsync(token).ConfigureAwait(false);
                try { return await Query(a, token).ConfigureAwait(false); }
                finally { gate.Release(); }
            });
            return new QuotaReply { view = view, accounts = accounts, rows = await Task.WhenAll(tasks).ConfigureAwait(false) };
        }
    }

    private async Task<QuotaSnapshot> Query(Slot slot, CancellationToken token)
    {
        var row = new QuotaSnapshot { id = slot.Id, email = slot.Email };
        try
        {
            var current = await Request("workspaces/current", token, slot.Key).ConfigureAwait(false);
            string id = Str(current, "activeWorkspaceId");
            if (id.Length == 0) id = Str(current, "workspaceId");
            if (!Regex.IsMatch(id, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,127}\z"))
                throw new Failure("workspace", "未找到当前工作区");
            var data = await Request("workspaces/" + id + "/billing/preflight", token, slot.Key, id).ConfigureAwait(false);
            ReadPlan(data, id, row);
            row.fetchedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
        catch (Failure e) { row.code = e.Code; row.message = e.Message; }
        catch
        {
            token.ThrowIfCancellationRequested();
            row.code = "unavailable";
            row.message = "刷新失败，请检查网络后重试";
        }
        return row;
    }

    private static BigInteger Credits(Json window, string field)
    {
        string value = Str(window, field);
        if (!Regex.IsMatch(value, @"\A[0-9]{1,80}\z")) throw new InvalidDataException();
        return BigInteger.Parse(value, CultureInfo.InvariantCulture);
    }

    private static void ReadPlan(Json data, string id, QuotaSnapshot row)
    {
        var plan = Field(data, "codingPlan") as Json ?? data;
        if ((data.ContainsKey("workspaceId") && Str(data, "workspaceId") != id) ||
            (plan.ContainsKey("workspaceId") && Str(plan, "workspaceId") != id) ||
            (data.ContainsKey("workspaceMemberId") && plan.ContainsKey("workspaceMemberId") &&
                !Object.Equals(data["workspaceMemberId"], plan["workspaceMemberId"])))
            throw new Failure("workspace", "工作区信息不一致");
        var windows = Field(plan, "windows") as object[];
        if (!(Field(plan, "eligible") is bool) || windows == null || windows.Length > 32)
            throw new Failure("plan", "未能识别套餐信息");
        if (!(bool)plan["eligible"]) throw new Failure("no_subscription", "当前工作区没有生效的套餐");
        var seen = new HashSet<string>();
        QuotaWindow five = null, week = null;
        foreach (var item in windows)
        {
            var window = item as Json;
            string policy = Str(window, "policyId");
            if (policy.Length == 0 || !seen.Add(policy) || !(Field(window, "durationSeconds") is int))
                throw new Failure("plan", "额度信息无效");
            int duration = (int)window["durationSeconds"];
            if (duration != 18000 && duration != 604800) continue;
            BigInteger used = Credits(window, "usedCredits"), remaining = Credits(window, "remainingCredits"), limit = Credits(window, "limitCredits");
            if (limit <= 0 || remaining != BigInteger.Max(0, limit - used)) throw new Failure("plan", "额度数据不一致");
            var quota = new QuotaWindow { percent = (double)remaining / (double)limit * 100, resetsAt = Str(window, "resetsAt") };
            if (duration == 18000 && five == null) five = quota;
            if (duration == 604800 && week == null) week = quota;
        }
        if (five == null && week == null) throw new Failure("unsupported", "套餐没有 5 小时或 7 天额度");
        row.fiveHour = five;
        row.weekly = week;
    }
}
