using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal sealed class ClientTests : HttpMessageHandler
{
    private static void Check(bool ok, string reason) { if (!ok) throw new Exception(reason); }
    private const string Api = "https://amr-api.open-design.ai/api/v1/";
    private const string Devices = "cli/device-authorizations";
    private const string TestKey = "vela_ctrl_demo0000";
    private string profile = "a", scenario = "";
    private int polls, opens, quotaCalls;
    private bool pending;

    private static HttpResponseMessage Reply(object value, int status = 200)
    {
        return new HttpResponseMessage((HttpStatusCode)status) {
            Content = new StringContent(new JavaScriptSerializer().Serialize(value), Encoding.UTF8, "application/json")
        };
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken token)
    {
        string url = r.RequestUri.AbsoluteUri;
        Check(url.StartsWith(Api, StringComparison.Ordinal) && !r.Headers.Contains("Cookie"), "Wrong API host or cookies");
        string route = url.Substring(Api.Length);
        if (route.StartsWith(Devices, StringComparison.Ordinal))
        {
            Check(r.Method == HttpMethod.Post && r.Headers.Authorization == null, "Unexpected device authentication");
            string data = await r.Content.ReadAsStringAsync();
            if (route == Devices)
            {
                Check(data.Contains("OpenDesignWidget") && !data.Contains("Secret"), "Device creation body");
                return Reply(new { deviceId = "dev-1", deviceSecret = "sensitive_test_string", userCode = "ABC123",
                    activationUrl = scenario == "badUrl" ? "https://open-design.ai.example.org/" : "https://open-design.ai/cloud/cli/activate",
                    expiresAt = DateTimeOffset.UtcNow.AddMinutes(scenario == "expired" ? -1 : 4).ToString("o"), pollIntervalSeconds = 1 });
            }
            Check(route == Devices + "/dev-1/token" && data == "{\"deviceSecret\":\"sensitive_test_string\"}", "Poll data");
            polls++;
            if (pending) { pending = false; return Reply(new { status = "pending" }, 202); }
            if (scenario == "denied") return Reply(new { status = "denied" }, 403);
            return Reply(new { status = "approved", controlKey = TestKey + profile, runtimeKey = "discard_this" });
        }
        Check(r.Method == HttpMethod.Get && r.Headers.Authorization.Scheme == "Bearer", "Query authentication");
        string key = r.Headers.Authorization.Parameter;
        string owner = key == TestKey + "a" ? "a" : key == TestKey + "b" ? "b" : null;
        Check(owner != null, "Wrong control key");
        if (route == "me") return Reply(new { id = owner, email = owner + "@example.com" });
        if (route == "workspaces/current")
        {
            if (owner == "b" && scenario == "revoked") return Reply(new { }, 401);
            if (scenario == "redirect") return Reply(new { }, 302);
            return Reply(new { activeWorkspaceId = "ws-" + owner });
        }
        Check(route == "workspaces/ws-" + owner + "/billing/preflight" &&
            r.Headers.GetValues("x-vela-workspace-id").Single() == "ws-" + owner, "Mixed workspaces");
        Interlocked.Increment(ref quotaCalls);
        bool a = owner == "a";
        var windows = new[] {
            new { policyId = "long", durationSeconds = 604800, usedCredits = "5", limitCredits = "100", remainingCredits = "95", resetsAt = "2030-01-01T00:00:00Z" },
            new { policyId = "short", durationSeconds = 18000, usedCredits = a ? "149" : "1100", limitCredits = "1000",
                remainingCredits = scenario == "badPlan" ? "12" : a ? "851" : "0", resetsAt = (string)null }
        };
        if (scenario == "emptyPlan") return Reply(new { eligible = false, windows = new object[0] });
        if (!a) return Reply(new { workspaceId = "ws-b", eligible = true, windows });
        return Reply(new { workspaceMemberId = "member", codingPlan = new {
            workspaceId = scenario == "conflict" ? "ws-b" : "ws-a", workspaceMemberId = scenario == "otherMember" ? "other" : "member",
            eligible = true, windows } });
    }

    private void Browser(string url)
    {
        Check(url == "https://open-design.ai/cloud/cli/activate?deviceId=dev-1&userCode=ABC123", "Unsafe activation link");
        opens++;
    }

    private async Task Run()
    {
        string folder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "client-test-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(folder, "accounts.dat");
        var token = CancellationToken.None;
        var add = OpenDesignClient.NewAccount();
        Func<string, bool> ok = email => email == profile + "@example.com";
        using (var client = new OpenDesignClient(path, this, Browser))
        {
            var initial = await client.FetchAsync("obsolete", token);
            Check(initial.accounts.Length == 0 && initial.rows.Single().NeedsLogin && opens == 0 && !File.Exists(path), "Initial setup");
            foreach (var option in new[] { "badUrl", "expired" })
            {
                scenario = option;
                Check((await client.AuthorizeAsync(add, ok, token)).code == (option == "expired" ? "expired" : "invalid") && opens == 0, "Reject invalid start");
            }
            scenario = "";
            using (var cancel = new CancellationTokenSource())
            {
                var login = client.AuthorizeAsync(add, ok, cancel.Token);
                cancel.Cancel();
                await login;
                Check(polls == 0 && !File.Exists(path), "Cancel cannot save");
            }
            scenario = "denied";
            Check((await client.AuthorizeAsync(add, ok, token)).code == "denied" && !File.Exists(path), "Denied");
            scenario = "";
            pending = true;
            Check((await client.AuthorizeAsync(add, ok, token)).code == "authorized" && polls == 3, "Pending then approved");
            var saved = File.ReadAllBytes(path);
            var text = Encoding.UTF8.GetString(saved);
            Check(!text.Contains(TestKey) && !text.Contains("@example.com") && !text.Contains("discard_this"), "Plaintext in account file");
            Check((await client.AuthorizeAsync(add, ok, token)).code == "duplicate" && File.ReadAllBytes(path).SequenceEqual(saved), "Duplicate overwrote authorization");
            var first = (await client.FetchAsync("all", token)).rows.Single();
            profile = "b";
            Check((await client.AuthorizeAsync(first, ok, token)).code == "mismatch" && File.ReadAllBytes(path).SequenceEqual(saved), "Wrong login replaced account");
            Check((await client.AuthorizeAsync(add, ok, token)).code == "authorized", "Second account");
        }
        using (var client = new OpenDesignClient(path, new ClientTests(), Browser))
        {
            var rows = (await client.FetchAsync("obsolete", token)).rows;
            Check(rows.Length == 2 && rows[0].email == "a@example.com" && rows[1].email == "b@example.com", "Restart or account order");
            Check(Math.Abs(rows[0].fiveHour.percent - 85.1) < 0.0001 && rows[0].weekly.percent == 95 && rows[1].fiveHour.percent == 0, "Remaining credits");
            Check(rows[0].weekly.resetsAt == "2030-01-01T00:00:00Z", "Reset time");
        }
        var api = new ClientTests();
        using (var client = new OpenDesignClient(path, api, Browser))
        {
            var rows = (await client.FetchAsync("all", token)).rows;
            string a = rows[0].id, b = rows[1].id;
            var single = await client.FetchAsync(b, token);
            Check(single.rows.Single().id == b && single.accounts.Length == 2 && api.quotaCalls == 3, "Single-account scope");
            api.scenario = "revoked";
            var partial = (await client.FetchAsync("all", token)).rows;
            Check(partial[0].weekly != null && partial[1].NeedsLogin && partial[1].weekly == null, "Revoked account affected others");
            foreach (var mode in new[] { "conflict", "otherMember", "redirect", "badPlan", "emptyPlan" })
            {
                api.scenario = mode;
                var row = (await client.FetchAsync(a, token)).rows.Single();
                Check(row.message != null && row.fiveHour == null && row.weekly == null, "Accepted " + mode);
            }
            api.scenario = "";
            api.profile = "b";
            Check((await client.AuthorizeAsync(partial[1], email => true, token)).code == "authorized", "Renewal");
            client.Remove(a);
            Check((await client.FetchAsync(a, token)).rows.Single().id == b, "Remove first");
            client.Remove(b);
            Check(!File.Exists(path) && (await client.FetchAsync("all", token)).accounts.Length == 0, "Remove final");
            File.WriteAllText(path, "damaged");
            Check((await client.FetchAsync("all", token)).code == "store" && File.ReadAllText(path) == "damaged", "Unreadable account file");
            File.Delete(path);
        }
        Directory.Delete(folder);
        Console.WriteLine("Passed: device login, cancellation, expiry, denial, encrypted persistence, identity, workspaces, remaining quotas, renewal and removal.");
    }

    internal static void Main() { new ClientTests().Run().GetAwaiter().GetResult(); }
}
