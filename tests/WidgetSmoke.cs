using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// Runs the real form with a private settings file, no tray icon and no network.
internal static class WidgetSmoke
{
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    private static void CheckShellStyle()
    {
        const int GWL_EXSTYLE = -20, WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000;
        int flags = GetWindowLong(form.Handle, GWL_EXSTYLE);
        Check(!form.ShowInTaskbar && (flags & WS_EX_TOOLWINDOW) != 0 && (flags & WS_EX_APPWINDOW) == 0,
            "Widget must stay out of Alt+Tab and the taskbar");
    }

    private static BalanceWidget form;
    private static readonly string Output = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
    private static readonly TaskCompletionSource<QuotaReply> delayed = new TaskCompletionSource<QuotaReply>();
    private static bool started, authorized;
    private static string settings;
    private static TaskCompletionSource<QuotaReply> pendingLogin;
    private static string loginTarget;
    private static Task<QuotaReply> Login(QuotaSnapshot item, Func<string, bool> confirm, CancellationToken token)
    {
        loginTarget = item.id;
        pendingLogin = new TaskCompletionSource<QuotaReply>();
        token.Register(() => pendingLogin.TrySetCanceled());
        return pendingLogin.Task;
    }

    private static QuotaSnapshot Account(string id, string label, double five, double week)
    {
        return new QuotaSnapshot {
            id = id, label = label, fetchedAt = DateTimeOffset.Now.ToUnixTimeMilliseconds(),
            fiveHour = new QuotaWindow { percent = five, resetsAt = DateTime.UtcNow.AddMinutes(237.5).ToString("o") },
            weekly = new QuotaWindow { percent = week, resetsAt = DateTime.UtcNow.AddHours(166).ToString("o") }
        };
    }

    private static QuotaReply Reply(string view, params QuotaSnapshot[] rows)
    {
        return new QuotaReply { view = view, accounts = rows, rows = rows };
    }

    private static Task<QuotaReply> Query(string view, CancellationToken token)
    {
        var first = Account("default", "默认账号", 85.1, 95);
        var second = Account("work-demo", "工作账号", 43.7, 72.2);
        first.email = "personal@example.com";
        second.email = "work@example.com";
        if (authorized)
        {
            var third = Account("third-demo", "另一个账号", 76.2, 87);
            third.email = "other@example.com";
            return Task.FromResult(Reply(view, first, second, third));
        }
        if (view == "default") { started = true; return delayed.Task; }
        if (view == "all") return Task.FromResult(Reply(view, first, second));
        var result = Reply(view, view == "initial" ? first : second);
        result.accounts = new AccountInfo[] { first, second };
        return Task.FromResult(result);
    }

    private static void Check(bool ok, string error) { if (!ok) throw new Exception(error); }
    private static bool Has(string text) { return form.Controls.OfType<Label>().Any(c => c.Text == text && c.Visible); }
    private static void Wait(Func<bool> condition)
    {
        var end = DateTime.Now.AddSeconds(5);
        do {
            Application.DoEvents();
            if (condition()) return;
            Thread.Sleep(10);
        } while (DateTime.Now < end);
        throw new Exception("Timed out: " + String.Join(" | ", form.Controls.OfType<Label>().Select(c => c.Text)));
    }
    private static void Call(string method, params object[] args)
    {
        typeof(BalanceWidget).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(form, args);
    }
    private static void Snapshot(string name)
    {
        Application.DoEvents();
        using (var bitmap = new Bitmap(form.Width, form.Height))
        {
            form.DrawToBitmap(bitmap, form.ClientRectangle);
            bitmap.Save(Path.Combine(Output, name + ".png"), System.Drawing.Imaging.ImageFormat.Png);
        }
        foreach (Control c in form.Controls)
            if (c.Visible) Check(form.ClientRectangle.Contains(c.Bounds), "Out of bounds: " + c.Text);
    }
    [STAThread]
    private static int Main()
    {
        try { Run(); return 0; }
        catch (Exception e)
        {
            for (; e != null; e = e.InnerException)
            {
                Console.Error.WriteLine(e.GetType().Name);
                Console.Error.WriteLine(e.Message);
                Console.Error.WriteLine(e.StackTrace);
            }
            return 1;
        }
    }
    private static void Run()
    {
        Application.EnableVisualStyles();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Control.CheckForIllegalCrossThreadCalls = true;
        string folder = Path.Combine(Output, "window-test-" + Guid.NewGuid());
        settings = Path.Combine(folder, "window.json");
        Directory.CreateDirectory(folder);
        File.WriteAllText(settings, "{\"Pinned\":false,\"AccountView\":\"initial\",\"Zoom\":100}");
        using (form = new BalanceWidget(settings, Query, Login) { Opacity = 0 })
        {
            form.Shown += (sender, e) => form.BeginInvoke(new Action(Exercise));
            Application.Run(form);
        }
        Check(!File.ReadAllText(settings).Contains("模拟账号") && !File.ReadAllText(settings).Contains("@"), "Account label persisted");
        using (var reopened = new BalanceWidget(settings, Query, Login))
        {
            Check(reopened.HasPicture && File.ReadAllText(settings).Contains("\"BackgroundMode\":\"custom\""), "Custom background did not persist");
            Check(Math.Abs(reopened.Opacity - .95) < .001, "Opacity did not survive restart");
        }
        File.Delete(Path.Combine(folder, "background.img"));
        using (var fallback = new BalanceWidget(settings, Query, Login))
            Check(fallback.HasPicture, "Missing image did not fall back to built-in illustration");
        File.Delete(settings);
        Directory.Delete(folder);
        Console.WriteLine("Passed: background selection, persistence, fallback, opacity, captions, account switching, late replies, login, cancel, refresh, paging, scale, layout and settings.");
    }
    private static void Exercise()
    {
        using (var menu = new ContextMenuStrip())
        {
            Wait(() => Has("85.1%") && Has("95%"));
            CheckShellStyle();
            Call("TogglePin");
            CheckShellStyle();
            Call("TogglePin");
            Check(form.HasPicture, "Built-in illustration not loaded with legacy settings");
            Check(Has("5h 可用") && Has("7 天可用") && Has("personal@example.com") && !Has("API 钱包余额"), "Wrong captions");
            Snapshot("single");
            Call("ShowReply", new QuotaReply { view = "all", accounts = new AccountInfo[0], rows = new[] { OpenDesignClient.NewAccount() } });
            Check(Has("登录 OpenDesign") && !Has("5h 可用"), "Empty login screen missing");
            Snapshot("empty");
            var start = form.Controls.OfType<Button>().Single(b => b.AccessibleName == "去授权");
            start.PerformClick();
            Wait(() => start.AccessibleName == "取消授权");
            Check(loginTarget == "new", "Wrong initial login target");
            start.PerformClick();
            Wait(() => Has("已取消授权"));
            Call("ShowReply", Query("initial", CancellationToken.None).Result);
            Call("FillAccountMenu", menu.Items);
            menu.Items[1].PerformClick();
            Wait(() => Has("work@example.com") && Has("personal@example.com"));
            Snapshot("multi");
            Call("FillAccountMenu", menu.Items);
            Check(menu.Items[0].Text == "添加账号…" && menu.Items[7].Text == "移除账号", "Account actions missing");
            menu.Items[0].PerformClick();
            Wait(() => Has("请在浏览器中核对邮箱并授权"));
            form.Controls.OfType<Button>().Single(b => b.AccessibleName == "取消授权").PerformClick();
            Wait(() => Has("已取消授权") && Has("work@example.com") && Has("personal@example.com"));
            Call("FillAccountMenu", menu.Items);
            Check(menu.Items[4].Text == "work@example.com", "Email missing in account selector");
            menu.Items[3].PerformClick();
            Wait(() => started);
            menu.Items[4].PerformClick();
            Wait(() => Has("43.7%") && Has("72.2%") && !Has("85.1%") && Has("work@example.com"));
            delayed.SetResult(Reply("default", Account("default", "默认账号", 0, 0)));
            Thread.Sleep(100);
            Application.DoEvents();
            Check(Has("43.7%") && !Has("0%"), "Stale reply replaced current account");
            Snapshot("selected");
            var failed = new QuotaSnapshot { id = "work-demo", label = "工作账号", code = "unavailable", message = "刷新失败" };
            var other = new QuotaSnapshot { id = "default", label = "默认账号", code = "unavailable", message = "刷新失败" };
            Call("ShowReply", Reply("all", other, failed));
            Check(failed.fiveHour.percent == 43.7 && other.fiveHour == null, "Stale data crossed accounts");
            var revoked = new QuotaSnapshot { id = "work-demo", label = "工作账号", code = "unauthorized", message = "请重新授权" };
            Call("ShowReply", Reply("work-demo", revoked));
            Check(!Has("43.7%") && Has("请重新授权"), "Revoked account kept its old reading");
            Check(form.Controls.OfType<Button>().Any(b => b.AccessibleName == "重新授权" && b.Visible), "Reauthorize button missing");
            var first = Account("default", "默认账号", 85.1, 95);
            var second = Account("work-demo", "工作账号", 43.7, 72.2);
            first.email = "personal@example.com";
            second.email = "work@example.com";
            var third = new QuotaSnapshot { id = "third-demo", label = "other@example.com", code = "credential", message = "此账号尚未授权" };
            Call("ShowReply", Reply("all", first, second, third));
            Snapshot("authorize");
            var button = form.Controls.OfType<Button>().Single(b => b.AccessibleName == "去授权");
            button.PerformClick();
            Wait(() => button.AccessibleName == "取消授权");
            Check(loginTarget == "third-demo", "Wrong account selected for login");
            Snapshot("waiting");
            button.PerformClick();
            Wait(() => Has("已取消授权"));
            button.PerformClick();
            authorized = true;
            pendingLogin.SetResult(new QuotaReply { code = "authorized" });
            Wait(() => Has("76.2%") && Has("other@example.com") && Has("85.1%"));
            Snapshot("authorized");
            var background = form.ContextMenuStrip.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "背景设置");
            var intensity = background.DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Text == "图片透明度");
            intensity.DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Text == "45%").PerformClick();
            Snapshot("art45");
            intensity.DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Text == "55%").PerformClick();
            string file = Path.Combine(Path.GetDirectoryName(settings), "custom.png");
            using (Bitmap icon = form.Icon.ToBitmap()) icon.Save(file, System.Drawing.Imaging.ImageFormat.Png);
            Call("SelectBackground", "custom", file);
            File.Delete(file);
            Check(form.HasPicture, "Custom image could not be loaded");
            using (var sample = new WidgetBackground(settings))
            {
                Check(sample.TrySelect("custom") && sample.HasPicture, "Custom copy missing");
                Check(!sample.TrySelect("custom", settings) && sample.HasPicture, "Invalid image replaced the current one");
                Check(sample.TrySelect("custom"), "Invalid import damaged the saved copy");
            }
            background.DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Text == "纯色背景").PerformClick();
            Check(!form.HasPicture, "Plain background failed");
            Snapshot("plain");
            background.DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Text == "内置插画").PerformClick();
            Check(form.HasPicture, "Illustration could not be restored");
            var many = Enumerable.Range(1, 11).Select(i => Account("demo-id-" + i, "模拟账号 " + i, 100 - i, i)).ToArray();
            many[1].message = "此账号尚未授权";
            many[1].code = "credential";
            many[1].fiveHour = many[1].weekly = null;
            many[1].fetchedAt = 0;
            Call("ShowReply", Reply("all", many));
            Call("ChangeZoom", 125, false);
            Snapshot("paged");
            Call("ChangePage", 1);
            Check(!Has("模拟账号 1"), "Page did not change");
            Call("ChangeZoom", 80, false);
            Snapshot("small");
            Call("ChangeZoom", 200, false);
            Snapshot("large");
            CheckShellStyle();
            background.DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Text == "上次选择的图片").PerformClick();
            Check(form.HasPicture, "Reselecting previous background failed");
            form.Close();
        }
    }
}
