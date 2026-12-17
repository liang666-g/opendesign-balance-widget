using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class Program
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [STAThread]
    private static void Main()
    {
        bool firstInstance;
        using (var instance = new Mutex(true, @"Local\OpenDesignBalanceWidget", out firstInstance))
        {
            if (!firstInstance) return;
            SetCurrentProcessExplicitAppUserModelID("OpenDesignBalanceWidget.Desktop");
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new BalanceWidget());
        }
    }
}

public sealed class QuotaWindow
{
    public double percent { get; set; }
    public string resetsAt { get; set; }
}

public class AccountInfo
{
    public string id { get; set; }
    public string label { get; set; }
    public string email { get; set; }
    public string DisplayName { get { return String.IsNullOrEmpty(email) ? label : email; } }
}

public sealed class QuotaReply
{
    public string email { get; set; }
    public string view { get; set; }
    public AccountInfo[] accounts { get; set; }
    public QuotaSnapshot[] rows { get; set; }
    public string code { get; set; }
    public string message { get; set; }
}

public sealed class QuotaSnapshot : AccountInfo
{
    public bool NeedsLogin { get { return code == "credential" || code == "unauthorized"; } }
    public string code { get; set; }
    public string message { get; set; }
    public QuotaWindow fiveHour { get; set; }
    public QuotaWindow weekly { get; set; }
    public long fetchedAt { get; set; }
}

public sealed class WidgetSettings
{
    public WidgetSettings()
    {
        Pinned = true;
        Zoom = 100;
        AccountView = "dsh";
        BackgroundMode = "art";
        ImageTransparency = 55;
        WindowTransparency = 5;
    }
    public string BackgroundMode { get; set; }
    public int ImageTransparency { get; set; }
    public int WindowTransparency { get; set; }
    public string AccountView { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public bool HasPosition { get; set; }
    public bool Pinned { get; set; }
    public int Zoom { get; set; }
}

internal static class LoginStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "OpenDesignBalanceWidget";
    internal static readonly string AppDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Name);
    private static readonly string InstalledPath = Path.Combine(AppDirectory, "OpenDesignWidget.exe");
    private static readonly string Command = "\"" + InstalledPath + "\"";

    internal static bool IsEnabled()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
            return key != null && String.Equals(key.GetValue(Name) as string, Command, StringComparison.OrdinalIgnoreCase);
    }

    internal static void SetEnabled(bool enabled)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (!enabled)
            {
                key.DeleteValue(Name, false);
                return;
            }

            if (!String.Equals(Application.ExecutablePath, InstalledPath, StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(AppDirectory);
                File.Copy(Application.ExecutablePath, InstalledPath, true);
            }
            key.SetValue(Name, Command, RegistryValueKind.String);
        }
    }
}

internal static class DshBilling
{
    private const string ExeName = "DeepSeek Harness.exe";

    internal static string FindHarness()
    {
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            foreach (var path in new[] { @"Software\Microsoft\Windows\CurrentVersion\Uninstall", @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
            {
                using (var uninstall = hive.OpenSubKey(path))
                {
                    if (uninstall == null) continue;
                    foreach (string name in uninstall.GetSubKeyNames())
                    {
                        using (var entry = uninstall.OpenSubKey(name))
                        {
                            if (entry == null || !String.Equals(entry.GetValue("DisplayName") as string, "DeepSeek Harness", StringComparison.OrdinalIgnoreCase)) continue;
                            string directory = entry.GetValue("InstallLocation") as string;
                            if (String.IsNullOrWhiteSpace(directory)) continue;
                            string exe = Path.Combine(directory.Trim('"'), ExeName);
                            if (File.Exists(exe)) return exe;
                        }
                    }
                }
            }
        }

        foreach (string directory in new[] {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "DeepSeek Harness"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "DeepSeek Harness") })
        {
            string exe = Path.Combine(directory, ExeName);
            if (File.Exists(exe)) return exe;
        }
        return null;
    }

    private static string WorkerSource()
    {
        using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("OpenDesignWidget.Data"))
        using (var reader = new StreamReader(stream, Encoding.UTF8)) return reader.ReadToEnd();
    }

    private static ProcessStartInfo WorkerStart(string executable, string args)
    {
        var start = new ProcessStartInfo(executable, "--expose-internals --input-type=module " + args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(executable)
        };
        start.EnvironmentVariables["ELECTRON_RUN_AS_NODE"] = "1";
        start.EnvironmentVariables.Remove("NODE_OPTIONS");
        return start;
    }

    internal static async Task<QuotaReply> FetchAsync(string view, CancellationToken cancellation)
    {
        string executable = FindHarness();
        if (executable == null) return new QuotaReply { code = "dependencies", message = "未找到 DeepSeek Harness 桌面版" };
        var start = WorkerStart(executable, "-");
        start.EnvironmentVariables["OPENDESIGN_WIDGET_VIEW"] = view ?? "dsh";
        using (Process child = Process.Start(start))
        using (cancellation.Register(() => Stop(child)))
        {
            Task<string> output = child.StandardOutput.ReadToEndAsync();
            Task drainErrors = child.StandardError.BaseStream.CopyToAsync(Stream.Null);
            byte[] code = Encoding.UTF8.GetBytes(WorkerSource());
            await child.StandardInput.BaseStream.WriteAsync(code, 0, code.Length).ConfigureAwait(false);
            child.StandardInput.Close();

            Task response = Task.WhenAll(output, drainErrors);
            if (await Task.WhenAny(response, Task.Delay(TimeSpan.FromSeconds(24), cancellation)).ConfigureAwait(false) != response)
            {
                Stop(child);
                await response.ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                return new QuotaReply { code = "unavailable", message = "额度查询超时 · 点击刷新重试" };
            }

            await response.ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            return new JavaScriptSerializer { MaxJsonLength = 32768 }.Deserialize<QuotaReply>(output.Result);
        }
    }

    // Keep stdin open for a single account confirmation after browser approval.
    // Only the embedded module is executable. All user data travels as JSON.
    private const string LoginArgs = "--eval \"import {createInterface} from 'node:readline';" +
        "const lines=createInterface({input:process.stdin,crlfDelay:Infinity})[Symbol.asyncIterator]();" +
        "const app=await import('data:text/javascript;base64,'+(await lines.next()).value);" +
        "await app.runLogin(lines);\"";

    internal static async Task<QuotaReply> AuthorizeAsync(QuotaSnapshot account, Func<string, bool> confirm, CancellationToken token)
    {
        string executable = FindHarness();
        if (executable == null) return new QuotaReply { code = "dependencies", message = "未找到 DeepSeek Harness 桌面版" };
        var json = new JavaScriptSerializer { MaxJsonLength = 4096 };
        var payload = json.Serialize(new { account.id, account.label, account.code });
        using (var child = Process.Start(WorkerStart(executable, LoginArgs)))
        using (token.Register(() => Stop(child)))
        {
            try
            {
                Task drain = child.StandardError.BaseStream.CopyToAsync(Stream.Null);
                string script = Convert.ToBase64String(Encoding.UTF8.GetBytes(WorkerSource()));
                byte[] input = Encoding.UTF8.GetBytes(script + "\n" + payload + "\n");
                await child.StandardInput.BaseStream.WriteAsync(input, 0, input.Length);
                var reply = json.Deserialize<QuotaReply>(await child.StandardOutput.ReadLineAsync());
                token.ThrowIfCancellationRequested();
                if (reply.code == "verify")
                {
                    bool save = confirm(reply.email);
                    token.ThrowIfCancellationRequested();
                    byte[] decision = Encoding.ASCII.GetBytes(save ? "save\n" : "cancel\n");
                    await child.StandardInput.BaseStream.WriteAsync(decision, 0, decision.Length);
                    child.StandardInput.Close();
                    reply = json.Deserialize<QuotaReply>(await child.StandardOutput.ReadLineAsync());
                }
                else child.StandardInput.Close();
                await drain;
                return reply;
            }
            finally { Stop(child); }
        }
    }

    private static void Stop(Process child)
    {
        try { if (!child.HasExited) child.Kill(); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}

// Draw one continuous cover image for the entire form. Transparent WinForms
// children repaint their parent's background, so cache it at the current DPI.
internal sealed class WidgetBackground : IDisposable
{
    private Bitmap picture, surface;
    private readonly string customFile;
    private bool builtIn;
    private int lastTransparency;
    internal bool HasPicture { get { return picture != null; } }
    internal bool HasCustom { get { return File.Exists(customFile); } }

    internal WidgetBackground(string settingsFile)
    {
        customFile = Path.Combine(Path.GetDirectoryName(settingsFile), "background.img");
    }

    private static Bitmap Decode(Stream stream)
    {
        using (var original = Image.FromStream(stream, true, true))
        {
            if (Array.IndexOf(original.PropertyIdList, 0x112) >= 0)
            {
                byte[] orientation = original.GetPropertyItem(0x112).Value;
                var operations = new[] { RotateFlipType.RotateNoneFlipNone, RotateFlipType.RotateNoneFlipNone,
                    RotateFlipType.RotateNoneFlipX, RotateFlipType.Rotate180FlipNone, RotateFlipType.RotateNoneFlipY,
                    RotateFlipType.Rotate90FlipX, RotateFlipType.Rotate90FlipNone, RotateFlipType.Rotate270FlipX,
                    RotateFlipType.Rotate270FlipNone };
                if (orientation.Length > 0 && orientation[0] > 1 && orientation[0] < operations.Length)
                    original.RotateFlip(operations[orientation[0]]);
            }
            return new Bitmap(original);
        }
    }

    // Validate before replacing either the current image or its local copy.
    internal bool TrySelect(string mode, string importPath = null)
    {
        Bitmap next = null;
        try
        {
            if (mode == "art")
            {
                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("OpenDesignWidget.Background"))
                {
                    if (stream == null) return false;
                    next = Decode(stream);
                }
            }
            else if (mode == "custom")
            {
                byte[] data = File.ReadAllBytes(importPath ?? customFile);
                using (var stream = new MemoryStream(data, false)) next = Decode(stream);
                if (importPath != null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(customFile));
                    string temp = customFile + ".tmp";
                    File.WriteAllBytes(temp, data);
                    if (HasCustom) File.Replace(temp, customFile, null);
                    else File.Move(temp, customFile);
                }
            }
            else if (mode != "plain") return false;
        }
        catch (Exception error)
        {
            if (next != null) next.Dispose();
            if (!(error is IOException || error is UnauthorizedAccessException || error is ArgumentException ||
                error is ExternalException || error is OutOfMemoryException || error is NotSupportedException)) throw;
            return false;
        }
        Dispose();
        picture = next;
        builtIn = mode == "art";
        return true;
    }

    internal void Paint(Graphics graphics, Size size, int transparency, Color background)
    {
        if (surface == null || size != surface.Size || lastTransparency != transparency)
        {
            if (surface != null) surface.Dispose();
            surface = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
            lastTransparency = transparency;
            using (var g = Graphics.FromImage(surface))
            {
                g.Clear(background);
                float cover = Math.Max((float)size.Width / picture.Width, (float)size.Height / picture.Height);
                int width = (int)Math.Ceiling(picture.Width * cover);
                int height = (int)Math.Ceiling(picture.Height * cover);
                // Keep the portrait's eyes in view even on a single, short row.
                int top = builtIn ? Math.Min(0, Math.Max(size.Height - height, (int)(size.Height * .46 - height * .43)))
                    : (size.Height - height) / 2;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                using (var attributes = new ImageAttributes())
                {
                    attributes.SetWrapMode(WrapMode.TileFlipXY);
                    g.DrawImage(picture, new Rectangle((size.Width - width) / 2, top, width, height),
                        0, 0, picture.Width, picture.Height, GraphicsUnit.Pixel, attributes);
                }
                var rect = new Rectangle(Point.Empty, size);
                using (var shade = new SolidBrush(Color.FromArgb((int)Math.Round(2.55 * transparency), 16, 17, 41)))
                    g.FillRectangle(shade, rect);
                // Keep the artwork visible between the window names on the left
                // and the reset times and percentages on the right.
                using (var sides = new LinearGradientBrush(rect, Color.Black, Color.Transparent, LinearGradientMode.Horizontal))
                {
                    Color ink = Color.FromArgb(19, 17, 44);
                    sides.InterpolationColors = new ColorBlend {
                        Positions = new[] { 0f, .25f, .40f, .67f, 1f },
                        Colors = new[] { Color.FromArgb(105, ink), Color.FromArgb(30, ink), Color.FromArgb(8, ink),
                            Color.FromArgb(67, ink), Color.FromArgb(118, ink) }
                    };
                    g.FillRectangle(sides, rect);
                }
                using (var edges = new LinearGradientBrush(rect, Color.Black, Color.Transparent, LinearGradientMode.Vertical))
                {
                    Color dark = Color.FromArgb(86, 12, 15, 32), clear = Color.FromArgb(0, 12, 15, 32);
                    edges.InterpolationColors = new ColorBlend {
                        Positions = new[] { 0f, .22f, .78f, 1f }, Colors = new[] { dark, clear, clear, dark }
                    };
                    g.FillRectangle(edges, rect);
                }
            }
        }
        graphics.DrawImageUnscaled(surface, 0, 0);
    }

    public void Dispose()
    {
        if (picture != null) picture.Dispose();
        if (surface != null) surface.Dispose();
        picture = surface = null;
    }
}

internal sealed class WidgetLabel : Label
{
    internal float Zoom = 1;

    protected override void OnPaint(PaintEventArgs args)
    {
        var g = args.Graphics;
        g.ScaleTransform(Zoom, Zoom);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        var widget = Parent as BalanceWidget;
        bool onImage = widget != null && widget.HasPicture;
        using (var brush = new SolidBrush(onImage ? widget.TextColor(ForeColor) : ForeColor))
        using (var layout = new StringFormat { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap,
            Trimming = StringTrimming.EllipsisCharacter, Alignment = TextAlign == ContentAlignment.MiddleRight ? StringAlignment.Far :
                TextAlign == ContentAlignment.MiddleCenter ? StringAlignment.Center : StringAlignment.Near })
        {
            if (onImage)
                using (var shadow = new SolidBrush(Color.FromArgb(175, 7, 9, 23)))
                    g.DrawString(Text, Font, shadow, new RectangleF(0, 1, Width / Zoom, Height / Zoom), layout);
            g.DrawString(Text, Font, brush, new RectangleF(0, 0, Width / Zoom, Height / Zoom), layout);
        }
        g.ResetTransform();
    }
}

internal sealed class BalanceWidget : Form
{
    // Apply the shell styles whenever WinForms creates or recreates the handle.
    protected override CreateParams CreateParams
    {
        get
        {
            const int WS_EX_TOOLWINDOW = 0x00000080, WS_EX_APPWINDOW = 0x00040000;
            var parameters = base.CreateParams;
            parameters.ExStyle = (parameters.ExStyle | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
            return parameters;
        }
    }

    private const int LayoutWidth = 368, HeaderHeight = 54, FooterHeight = 34;
    private const int PlanHeight = 88, NameHeight = 26;
    private const int DpiChangedMessage = 0x02E0;
    private const int MinimumZoom = 80, MaximumZoom = 200;
    private const int RefreshIntervalMs = 60000;

    [DllImport("user32.dll")]
    private static extern int GetDpiForWindow(IntPtr hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    private static readonly Color Background = Color.FromArgb(21, 25, 39);
    private static readonly Color Line = Color.FromArgb(48, 55, 79);
    private static readonly Color Muted = Color.FromArgb(165, 177, 203);
    private static readonly Color Bright = Color.FromArgb(242, 245, 255);
    private static readonly Color Violet = Color.FromArgb(164, 148, 255);
    private static readonly Color Mint = Color.FromArgb(96, 220, 188);
    private static readonly Color Amber = Color.FromArgb(255, 196, 116);
    private static readonly Font Small = new Font("Microsoft YaHei UI", 13, FontStyle.Regular, GraphicsUnit.Pixel);
    private static readonly Font Regular = new Font("Microsoft YaHei UI", 15, FontStyle.Regular, GraphicsUnit.Pixel);
    private static readonly Font Strong = new Font("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel);
    private static readonly Font AccountFont = new Font("Microsoft YaHei UI", 13, FontStyle.Bold, GraphicsUnit.Pixel);
    private static readonly Font SelectorFont = new Font("Microsoft YaHei UI", 12, FontStyle.Regular, GraphicsUnit.Pixel);
    private static readonly Font TitleFont = new Font("Segoe UI", 16, FontStyle.Bold, GraphicsUnit.Pixel);
    private static readonly string DefaultSettingsPath = Path.Combine(LoginStartup.AppDirectory, "window.json");

    private readonly ToolTip tips = new ToolTip { AutoPopDelay = 10000, InitialDelay = 400, ReshowDelay = 150 };
    private readonly System.Windows.Forms.Timer clock = new System.Windows.Forms.Timer { Interval = 10000 };
    private readonly System.Windows.Forms.Timer refreshTimer = new System.Windows.Forms.Timer { Interval = RefreshIntervalMs };
    private CancellationTokenSource request;
    private CancellationTokenSource login;
    private string loginId;
    private bool savingLogin;
    private readonly Label status, pageNumber;
    private readonly Button pin, refresh, accountButton, previousPage, nextPage;
    private readonly ContextMenuStrip picker = new ContextMenuStrip();
    private Control grip;
    private readonly ToolStripMenuItem pinItem;
    private readonly ToolStripMenuItem startupItem;
    private readonly NotifyIcon tray;
    private readonly WidgetSettings settings;
    private readonly WidgetBackground wallpaper;
    private readonly string settingsPath;
    private readonly Func<string, CancellationToken, Task<QuotaReply>> fetch;
    private readonly Func<QuotaSnapshot, Func<string, bool>, CancellationToken, Task<QuotaReply>> authorize;
    private readonly Dictionary<Control, Rectangle> layout = new Dictionary<Control, Rectangle>();
    private readonly List<ToolStripMenuItem> zoomOptions = new List<ToolStripMenuItem>();
    private readonly Image emblem;
    private AccountInfo[] accounts = new AccountInfo[0];
    private QuotaSnapshot[] displayed = new QuotaSnapshot[0];
    private readonly List<PlanRow> rows = new List<PlanRow>();
    private int page, pageSize = 1, pageCount = 1;
    private int layoutHeight = HeaderHeight + PlanHeight + FooterHeight;
    private bool dragged;
    private Control dragControl;
    private Point moveFrom, moveScreen, resizeFrom;
    private int resizeFromZoom, resizeFromHeight;
    private bool resizing;
    private int dpi = 96;
    private float scale = 1;

    internal BalanceWidget(string settingsFile = null, Func<string, CancellationToken, Task<QuotaReply>> query = null,
        Func<QuotaSnapshot, Func<string, bool>, CancellationToken, Task<QuotaReply>> loginAction = null)
    {
        fetch = query ?? DshBilling.FetchAsync;
        authorize = loginAction ?? DshBilling.AuthorizeAsync;
        settingsPath = settingsFile ?? DefaultSettingsPath;
        settings = LoadSettings(settingsPath);
        wallpaper = new WidgetBackground(settingsPath);
        if (!wallpaper.TrySelect(settings.BackgroundMode))
            settings.BackgroundMode = wallpaper.TrySelect("art") ? "art" : "plain";
        Opacity = 1 - settings.WindowTransparency / 100.0;
        Text = "OpenDesign 可用额度";
        AutoScaleMode = AutoScaleMode.None;
        ClientSize = new Size(LayoutWidth, layoutHeight);
        BackColor = Background;
        ForeColor = Bright;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = settings.Pinned;
        DoubleBuffered = true;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        using (Stream source = Assembly.GetExecutingAssembly().GetManifestResourceStream("OpenDesignWidget.Emblem"))
        {
            if (source == null) emblem = Icon.ToBitmap();
            else using (var original = Image.FromStream(source)) emblem = new Bitmap(original);
        }
        KeyPreview = true;

        var screen = Screen.FromPoint(Cursor.Position).WorkingArea;
        var corner = new Point(screen.Right - Width - 24, screen.Bottom - Height - 24);
        Location = settings.HasPosition ? new Point(settings.X, settings.Y) : corner;

        AddLabel("OpenDesign", 54, 14, 111, 30, TitleFont, Bright);
        accountButton = AddButton(165, 'a', "选择账号", () => picker.Show(accountButton, 0, accountButton.Height), 78);
        picker.Opening += (sender, args) => { FillAccountMenu(picker.Items); args.Cancel = false; };
        status = AddLabel("正在读取额度…", 34, 0, 293, 24, Small, Muted);
        previousPage = AddButton(230, '<', "上一页", () => ChangePage(-1));
        pageNumber = AddLabel("", 258, 0, 42, 24, Small, Muted, ContentAlignment.MiddleCenter);
        nextPage = AddButton(300, '>', "下一页", () => ChangePage(1));
        AddResizeGrip();

        pin = AddButton(247, 'p', "切换置顶", TogglePin);
        refresh = AddButton(281, 'r', "立即刷新", () => { var unused = RefreshAsync(); });
        AddButton(315, 'x', "关闭浮窗", Close);
        var menu = new ContextMenuStrip();
        menu.Items.Add("显示浮窗", null, (sender, args) => Activate());
        menu.Items.Add("立即刷新", null, (sender, args) => { var unused = RefreshAsync(); });
        var accountItem = new ToolStripMenuItem("选择账号");
        menu.Items.Add(accountItem);
        pinItem = new ToolStripMenuItem("始终置顶", null, (sender, args) => TogglePin());
        menu.Items.Add(pinItem);
        startupItem = new ToolStripMenuItem("登录 Windows 时启动", null, (sender, args) => ToggleStartup());
        menu.Items.Add(startupItem);
        menu.Opening += (sender, args) => {
            startupItem.Checked = LoginStartup.IsEnabled();
            FillAccountMenu(accountItem.DropDownItems);
        };
        var sizeMenu = new ToolStripMenuItem("显示大小");
        foreach (int percent in new[] { 100, 125, 150 })
        {
            var option = new ToolStripMenuItem(percent + "%") { Tag = percent, Checked = settings.Zoom == percent };
            option.Click += (sender, args) => ChangeZoom((int)((ToolStripMenuItem)sender).Tag);
            zoomOptions.Add(option);
            sizeMenu.DropDownItems.Add(option);
        }
        menu.Items.Add(sizeMenu);
        menu.Items.Add(CreateBackgroundMenu());
        menu.Items.Add("打开 DeepSeek Harness", null, (sender, args) =>
        {
            string app = DshBilling.FindHarness();
            if (app != null) Process.Start(new ProcessStartInfo(app) { UseShellExecute = true });
        });
        menu.Items.Add("关闭浮窗", null, (sender, args) => Close());
        ContextMenuStrip = menu;
        tray = new NotifyIcon { Text = Text, Icon = Icon, ContextMenuStrip = menu, Visible = query == null };
        tray.DoubleClick += (sender, args) => Activate();
        UpdatePin();

        AttachDrag(this);
        clock.Tick += (sender, args) => UpdateReadouts();
        refreshTimer.Tick += async (sender, args) => await RefreshAsync();
        Load += (sender, args) =>
        {
            dpi = GetDpiForWindow(Handle);
            ApplyLayout();
            Point preferred = settings.HasPosition ? new Point(settings.X, settings.Y) : new Point(screen.Right - Width - 24, screen.Bottom - Height - 24);
            Location = ClampPosition(preferred);
        };
        Shown += async (sender, args) =>
        {
            clock.Start();
            await RefreshAsync();
        };
        FormClosed += (sender, args) => {
            clock.Dispose();
            refreshTimer.Dispose();
            if (request != null) request.Cancel();
            if (login != null && !savingLogin) login.Cancel();
            SaveSettings();
            tray.Dispose();
            picker.Dispose();
            tips.Dispose();
        };
        KeyDown += (sender, args) => { if (args.KeyCode == Keys.F5) { args.Handled = true; var unused = RefreshAsync(); } };
    }

    internal bool HasPicture { get { return wallpaper != null && wallpaper.HasPicture; } }

    internal Color TextColor(Color color)
    {
        if (!HasPicture) return color;
        if (color == Violet) return Color.FromArgb(224, 211, 255);
        if (color == Muted) return Color.FromArgb(234, 237, 252);
        if (color == Bright) return Color.White;
        return color;
    }

    private ToolStripMenuItem CreateBackgroundMenu()
    {
        var menu = new ToolStripMenuItem("背景设置");
        menu.DropDownItems.Add("更换背景图片…", null, (sender, args) =>
        {
            using (var dialog = new OpenFileDialog {
                Title = "选择一张背景图片", Filter = "图片文件|*.jpg;*.jpeg;*.png;*.bmp",
                CheckFileExists = true, RestoreDirectory = true })
                if (dialog.ShowDialog(this) == DialogResult.OK) SelectBackground("custom", dialog.FileName);
        });
        var custom = new ToolStripMenuItem("上次选择的图片", null, (sender, args) => SelectBackground("custom"));
        var art = new ToolStripMenuItem("内置插画", null, (sender, args) => SelectBackground("art"));
        var plain = new ToolStripMenuItem("纯色背景", null, (sender, args) => SelectBackground("plain"));
        menu.DropDownItems.Add(custom);
        menu.DropDownItems.Add(art);
        menu.DropDownItems.Add(plain);
        menu.DropDownItems.Add(new ToolStripSeparator());
        var imageOptions = TransparencyMenu("图片透明度", new[] { 0, 20, 35, 45, 55, 65, 75, 85 }, true);
        menu.DropDownItems.Add(imageOptions);
        menu.DropDownItems.Add(TransparencyMenu("窗口透明度", new[] { 0, 5, 10, 15, 20, 30, 40, 50 }, false));
        menu.DropDownOpening += (sender, args) => {
            custom.Enabled = wallpaper.HasCustom;
            custom.Checked = settings.BackgroundMode == "custom";
            art.Checked = settings.BackgroundMode == "art";
            plain.Checked = settings.BackgroundMode == "plain";
            imageOptions.Enabled = HasPicture;
        };
        return menu;
    }

    private ToolStripMenuItem TransparencyMenu(string title, int[] values, bool image)
    {
        var menu = new ToolStripMenuItem(title);
        foreach (int percent in values)
        {
            var option = new ToolStripMenuItem(percent + "%") { Tag = percent };
            option.Click += (sender, args) =>
            {
                int value = (int)((ToolStripMenuItem)sender).Tag;
                if (image)
                {
                    settings.ImageTransparency = value;
                    Invalidate(true);
                }
                else
                {
                    settings.WindowTransparency = value;
                    Opacity = 1 - value / 100.0;
                }
                SaveSettings();
            };
            menu.DropDownItems.Add(option);
        }
        menu.DropDownOpening += (sender, args) =>
        {
            int current = image ? settings.ImageTransparency : settings.WindowTransparency;
            foreach (ToolStripMenuItem option in menu.DropDownItems) option.Checked = (int)option.Tag == current;
        };
        return menu;
    }

    private void SelectBackground(string mode, string path = null)
    {
        if (!wallpaper.TrySelect(mode, path))
        {
            MessageBox.Show(this, "无法载入或保存这张图片，已保留原背景。请另选一张 JPG、PNG 或 BMP 图片。",
                "更换背景", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        settings.BackgroundMode = mode;
        Invalidate(true);
        SaveSettings();
    }

    private Label AddLabel(string text, int x, int y, int w, int h, Font font, Color color, ContentAlignment align = ContentAlignment.MiddleLeft)
    {
        var label = new WidgetLabel { Text = text, Font = font, ForeColor = color, BackColor = Color.Transparent,
            TextAlign = align, Bounds = new Rectangle(x, y, w, h) };
        label.UseMnemonic = false;
        AttachDrag(label);
        Controls.Add(label);
        layout.Add(label, label.Bounds);
        return label;
    }

    private Button AddButton(int x, char symbol, string label, Action action, int width = 28)
    {
        var button = new Button { Bounds = new Rectangle(x, 14, width, 28), FlatStyle = FlatStyle.Flat,
            BackColor = Color.Transparent, ForeColor = Muted, Cursor = Cursors.Hand, AccessibleName = label, UseVisualStyleBackColor = false };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = Color.FromArgb(54, 227, 219, 255);
        button.FlatAppearance.MouseDownBackColor = Color.FromArgb(64, 67, 104);
        button.Paint += (sender, args) =>
        {
            args.Graphics.ScaleTransform(scale, scale);
            if (symbol == 'a') DrawAccountButton(args.Graphics, width);
            else DrawGlyph(args.Graphics, symbol, TextColor(symbol == 'p' && TopMost ? Violet : button.Enabled ? Muted : Line));
            args.Graphics.ResetTransform();
        };
        button.Click += (sender, args) => action();
        tips.SetToolTip(button, label);
        Controls.Add(button);
        layout.Add(button, button.Bounds);
        return button;
    }

    private void DrawAccountButton(Graphics g, int width)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        string caption = displayed.Length > 1 ? displayed.Length + "个账号" :
            displayed.Length == 1 && (accounts.Length > 1 || displayed[0].id != "default") ? displayed[0].label : "账号";
        using (var path = Rounded(new RectangleF(1, 1, width - 2, 26), 8))
        using (var background = new SolidBrush(HasPicture ? Color.FromArgb(168, 42, 35, 71) : Color.FromArgb(48, 46, 77)))
        using (var text = new SolidBrush(HasPicture ? Color.FromArgb(236, 228, 255) : Color.FromArgb(202, 193, 255)))
        using (var pen = new Pen(text, 1.5f))
        using (var format = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter })
        {
            g.FillPath(background, path);
            g.DrawString(caption, SelectorFont, text, new RectangleF(2, 0, width - 20, 28), format);
            g.DrawLines(pen, new[] { new Point(60, 12), new Point(64, 16), new Point(68, 12) });
        }
    }

    private void FillAccountMenu(ToolStripItemCollection items)
    {
        while (items.Count > 0) items[0].Dispose();
        AddViewOption(items, "dsh", "跟随 DSH 显示设置");
        AddViewOption(items, "all", "同时显示全部账号");
        if (accounts.Length > 0) items.Add(new ToolStripSeparator());
        foreach (AccountInfo account in accounts)
            AddViewOption(items, account.id, account.DisplayName.Replace("&", "&&"));
        items.Add(new ToolStripSeparator());
        items.Add("如何添加账号…", null, (sender, args) =>
            MessageBox.Show(this, "打开 DeepSeek Harness → 设置 → 费用 → 额度 → OpenDesign。\n\n" +
                "1. 输入新账号名称，点击「添加账号」。\n" +
                "2. 回到浮窗按 F5，点击新账号旁的「去授权」。\n" +
                "3. 在浏览器中确认登录的是目标账号并批准授权。\n" +
                "4. 授权后浮窗自动刷新，可从顶部切换或同时查看。", "添加 OpenDesign 账号",
                MessageBoxButtons.OK, MessageBoxIcon.Information));
    }

    private void AddViewOption(ToolStripItemCollection items, string view, string title)
    {
        var item = new ToolStripMenuItem(title) { Checked = settings.AccountView == view, Enabled = login == null };
        item.Click += async (sender, args) =>
        {
            if (login != null) return;
            if (settings.AccountView != view)
            {
                settings.AccountView = view;
                page = 0;
                SaveSettings();
                if (request != null) request.Cancel();
                displayed = new QuotaSnapshot[0];
                ApplyLayout();
            }
            await RefreshAsync();
        };
        items.Add(item);
    }

    private void AddResizeGrip()
    {
        grip = new Panel { Bounds = new Rectangle(333, layoutHeight - 33, 31, 30), BackColor = Color.Transparent,
            Cursor = Cursors.SizeNWSE, AccessibleName = "拖动调整浮窗大小" };
        grip.Paint += (sender, args) =>
        {
            var g = args.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(scale, scale);
            using (var pen = new Pen(TextColor(resizing ? Violet : Muted), 1.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawLine(pen, 8, 22, 22, 8);
                g.DrawLine(pen, 14, 22, 22, 14);
                g.DrawLine(pen, 20, 22, 22, 20);
            }
            g.ResetTransform();
        };
        grip.MouseDown += (sender, args) =>
        {
            if (args.Button != MouseButtons.Left) return;
            resizing = true;
            resizeFrom = Cursor.Position;
            resizeFromZoom = settings.Zoom;
            resizeFromHeight = layoutHeight;
            grip.Capture = true;
            grip.Invalidate();
        };
        grip.MouseMove += (sender, args) =>
        {
            if (!resizing || !grip.Capture) return;
            Point pointer = Cursor.Position;
            int zoom = ResizeZoom(resizeFromZoom, dpi, pointer.X - resizeFrom.X, pointer.Y - resizeFrom.Y);
            if (zoom != settings.Zoom) ChangeZoom(zoom, false);
        };
        grip.MouseUp += (sender, args) => { if (args.Button == MouseButtons.Left) FinishResize(grip); };
        grip.MouseCaptureChanged += (sender, args) => { if (!grip.Capture) FinishResize(grip); };
        tips.SetToolTip(grip, "按住右下角拖动，调整浮窗大小");
        Controls.Add(grip);
        layout.Add(grip, grip.Bounds);
    }

    private int ResizeZoom(int initial, int currentDpi, int dx, int dy)
    {
        double horizontal = (double)dx / LayoutWidth, vertical = (double)dy / resizeFromHeight;
        double delta = Math.Abs(horizontal) >= Math.Abs(vertical) ? horizontal : vertical;
        return LimitZoom(initial + (int)Math.Round(delta * 9600 / Math.Max(96, currentDpi)));
    }

    private static int LimitZoom(int percent) { return Math.Max(MinimumZoom, Math.Min(MaximumZoom, percent)); }

    private void FinishResize(Control grip)
    {
        if (!resizing) return;
        resizing = false;
        grip.Capture = false;
        grip.Invalidate();
        Location = ClampPosition(Location);
        SaveSettings();
    }

    private void ChangeZoom(int zoom, bool save = true)
    {
        settings.Zoom = LimitZoom(zoom);
        foreach (var option in zoomOptions) option.Checked = (int)option.Tag == settings.Zoom;
        ApplyLayout();
        if (!save) return;
        Location = ClampPosition(Location);
        SaveSettings();
    }

    private sealed class PlanRow
    {
        public int top;
        public Label name, detail, fiveTitle, fivePercent, fiveReset, weekTitle, weekPercent, weekReset;
        public Button loginButton;
        public QuotaSnapshot data;
    }

    private Button CreateLoginButton(PlanRow row, int y)
    {
        var button = new Button { Bounds = new Rectangle(261, y + 10, 86, 28), Cursor = Cursors.Hand,
            FlatStyle = FlatStyle.Flat, BackColor = Color.Transparent, UseVisualStyleBackColor = false };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = Line;
        button.FlatAppearance.MouseDownBackColor = Line;
        button.Paint += (sender, args) =>
        {
            var g = args.Graphics;
            g.ScaleTransform(scale, scale);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            bool pending = loginId != null && row.data != null && row.data.id == loginId;
            using (var path = Rounded(new RectangleF(1, 1, 84, 26), 8))
            using (var background = new SolidBrush(!button.Enabled || pending ? Line : Violet))
            using (var text = new SolidBrush(!button.Enabled ? Muted : pending ? Bright : Background))
            using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.FillPath(background, path);
                g.DrawString(button.AccessibleName, AccountFont, text, new RectangleF(0, 0, pending ? 86 : 72, 28), format);
                if (!pending)
                {
                    using (var pen = new Pen(text, 1.4f))
                    {
                        g.DrawLine(pen, 65, 18, 73, 10);
                        g.DrawLines(pen, new[] { new Point(66, 10), new Point(73, 10), new Point(73, 17) });
                    }
                }
            }
            g.ResetTransform();
        };
        button.Click += async (sender, args) =>
        {
            if (login == null) await StartLoginAsync(row.data);
            else if (row.data.id == loginId && !savingLogin) login.Cancel();
        };
        Controls.Add(button);
        layout.Add(button, button.Bounds);
        return button;
    }

    private PlanRow CreateRow(int y, bool showNames, bool needsLogin)
    {
        var row = new PlanRow();
        if (needsLogin)
        {
            row.top = y + NameHeight;
            row.name = AddLabel("", 21, y + 10, 234, 28, AccountFont, Violet);
            row.name.Cursor = Cursors.Hand;
            row.name.MouseClick += async (sender, args) => {
                if (args.Button == MouseButtons.Left && !dragged && login == null) await StartLoginAsync(row.data);
            };
            row.loginButton = CreateLoginButton(row, y);
            return row;
        }
        if (showNames)
        {
            row.name = AddLabel("", 21, y + 4, 326, 23, AccountFont, Violet);
            row.detail = AddLabel("", 156, y + 4, 191, 23, Small, Amber, ContentAlignment.MiddleRight);
            y += NameHeight;
        }
        row.top = y;
        row.fiveTitle = AddLabel("5h 可用", 21, y + 6, 78, 25, Regular, Bright);
        row.fiveReset = AddLabel("", 112, y + 6, 158, 25, Small, Muted, ContentAlignment.MiddleRight);
        row.fivePercent = AddLabel("", 270, y + 6, 77, 25, Strong, Bright, ContentAlignment.MiddleRight);
        row.weekTitle = AddLabel("7 天可用", 21, y + 45, 78, 25, Regular, Bright);
        row.weekReset = AddLabel("", 112, y + 45, 158, 25, Small, Muted, ContentAlignment.MiddleRight);
        row.weekPercent = AddLabel("", 270, y + 45, 77, 25, Strong, Bright, ContentAlignment.MiddleRight);
        return row;
    }

    private void ChangePage(int step)
    {
        if (login != null || page + step < 0 || page + step >= pageCount) return;
        page += step;
        ApplyLayout();
        Location = ClampPosition(Location);
    }

    private void ArrangeRows()
    {
        bool showNames = displayed.Length > 0;
        int rowHeight = PlanHeight + (showNames ? NameHeight : 0);
        int available = (int)(Screen.FromControl(this).WorkingArea.Height / scale) - HeaderHeight - FooterHeight - 24;
        pageSize = Math.Max(1, Math.Min(4, available / rowHeight));
        pageCount = Math.Max(1, (displayed.Length + pageSize - 1) / pageSize);
        page = Math.Min(page, pageCount - 1);
        if (loginId != null)
        {
            int active = Array.FindIndex(displayed, item => item.id == loginId);
            if (active >= 0) page = active / pageSize;
        }
        int count = Math.Max(1, Math.Min(pageSize, displayed.Length - page * pageSize));
        int first = page * pageSize;
        bool rebuild = rows.Count != count || (rows[0].name != null) != showNames;
        for (int i = 0; !rebuild && showNames && i < count; i++)
            rebuild = (rows[i].loginButton != null) != displayed[first + i].NeedsLogin;
        if (rebuild)
        {
            foreach (PlanRow row in rows)
            {
                foreach (Control label in new Control[] { row.name, row.detail, row.fiveTitle, row.fivePercent, row.fiveReset,
                    row.weekTitle, row.weekPercent, row.weekReset, row.loginButton })
                {
                    if (label == null) continue;
                    tips.SetToolTip(label, "");
                    layout.Remove(label);
                    label.Dispose();
                }
            }
            rows.Clear();
            int y = HeaderHeight;
            for (int i = 0; i < count; i++)
            {
                bool needsLogin = showNames && displayed[first + i].NeedsLogin;
                rows.Add(CreateRow(y, showNames, needsLogin));
                y += needsLogin ? 48 : rowHeight;
            }
            layoutHeight = y + FooterHeight;
        }
        for (int i = 0; i < rows.Count; i++)
        {
            PlanRow row = rows[i];
            row.data = displayed.Length == 0 ? null : displayed[page * pageSize + i];
            if (!showNames) continue;
            row.name.Text = row.data.DisplayName;
            if (row.loginButton != null)
            {
                bool pending = row.data.id == loginId;
                row.loginButton.Enabled = login == null || (pending && !savingLogin);
                row.loginButton.AccessibleName = pending ? (savingLogin ? "保存中…" : "取消授权") :
                    row.data.code == "unauthorized" ? "重新授权" : "去授权";
                tips.SetToolTip(row.name, row.data.DisplayName + (pending ? " · 等待浏览器确认" : " · 点击打开浏览器授权"));
                tips.SetToolTip(row.loginButton, pending ? "停止等待本次授权" : "在浏览器中授权此账号");
                continue;
            }
            bool showError = displayed.Length > 1 && row.data.message != null;
            row.detail.Visible = showError;
            row.detail.Text = showError ? row.data.message : "";
            layout[row.name] = new Rectangle(21, row.top - NameHeight + 4, showError ? 134 : 326, 23);
            tips.SetToolTip(row.name, String.IsNullOrEmpty(row.data.email) ? row.data.label :
                row.data.email + "  ·  " + row.data.label);
            tips.SetToolTip(row.detail, row.detail.Text);
        }
        int footer = layoutHeight - FooterHeight;
        layout[status] = new Rectangle(34, footer - 1, pageCount > 1 ? 194 : 293, 24);
        layout[grip] = new Rectangle(333, footer + 1, 31, 30);
        layout[previousPage] = new Rectangle(230, footer - 3, 28, 28);
        layout[nextPage] = new Rectangle(300, footer - 3, 28, 28);
        layout[pageNumber] = new Rectangle(258, footer - 1, 42, 24);
        previousPage.Visible = nextPage.Visible = pageNumber.Visible = pageCount > 1;
        previousPage.Enabled = login == null && page > 0;
        nextPage.Enabled = login == null && page + 1 < pageCount;
        pageNumber.Text = (page + 1) + "/" + pageCount;
        tips.SetToolTip(accountButton, displayed.Length == 1 ? displayed[0].DisplayName + " · 选择账号" : "切换账号或同时显示");
    }

    private void ApplyLayout()
    {
        scale = (dpi > 0 ? dpi : 96) * settings.Zoom / 9600f;
        SuspendLayout();
        ArrangeRows();
        ClientSize = new Size(ScalePixel(LayoutWidth), ScalePixel(layoutHeight));
        foreach (var entry in layout)
        {
            Rectangle r = entry.Value;
            var label = entry.Key as WidgetLabel;
            if (label != null) label.Zoom = scale;
            entry.Key.Bounds = new Rectangle(ScalePixel(r.X), ScalePixel(r.Y), ScalePixel(r.Width), ScalePixel(r.Height));
        }
        using (var outline = Rounded(new RectangleF(0, 0, Width, Height), 19 * scale)) Region = new Region(outline);
        ResumeLayout();
        UpdateReadouts();
        Invalidate(true);
    }

    private int ScalePixel(int logical) { return (int)Math.Round(logical * scale); }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == DpiChangedMessage && settings != null && IsHandleCreated)
        {
            dpi = (int)(message.WParam.ToInt64() & 0xFFFF);
            var suggested = (NativeRect)Marshal.PtrToStructure(message.LParam, typeof(NativeRect));
            ApplyLayout();
            if (dragControl == null && !resizing) Location = ClampPosition(new Point(suggested.Left, suggested.Top));
            message.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref message);
    }

    private void AttachDrag(Control control)
    {
        control.MouseDown += (sender, args) =>
        {
            if (args.Button != MouseButtons.Left) return;
            dragControl = control;
            dragged = false;
            moveFrom = Location;
            moveScreen = Cursor.Position;
            control.Capture = true;
        };
        control.MouseMove += (sender, args) =>
        {
            if (dragControl != control || !control.Capture) return;
            Point pointer = Cursor.Position;
            int dx = pointer.X - moveScreen.X, dy = pointer.Y - moveScreen.Y;
            if (!dragged && Math.Abs(dx) < 3 && Math.Abs(dy) < 3) return;
            dragged = true;
            Location = new Point(moveFrom.X + dx, moveFrom.Y + dy);
        };
        control.MouseUp += (sender, args) => { if (args.Button == MouseButtons.Left) FinishDrag(control); };
        control.MouseCaptureChanged += (sender, args) => { if (!control.Capture) FinishDrag(control); };
    }

    private void FinishDrag(Control control)
    {
        if (dragControl != control) return;
        dragControl = null;
        control.Capture = false;
        if (!dragged) return;
        Location = ClampPosition(Location);
        SaveSettings();
    }

    private Point ClampPosition(Point point)
    {
        Rectangle area = Screen.FromRectangle(new Rectangle(point, Size)).WorkingArea;
        return new Point(Math.Max(area.Left, Math.Min(point.X, area.Right - Width)), Math.Max(area.Top, Math.Min(point.Y, area.Bottom - Height)));
    }

    private void TogglePin()
    {
        TopMost = !TopMost;
        SaveSettings();
        UpdatePin();
    }

    private void ToggleStartup()
    {
        try
        {
            LoginStartup.SetEnabled(!LoginStartup.IsEnabled());
            startupItem.Checked = LoginStartup.IsEnabled();
        }
        catch (Exception error)
        {
            if (!(error is IOException || error is UnauthorizedAccessException || error is System.Security.SecurityException)) throw;
            MessageBox.Show(this, "未能更新登录自启动设置。", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void UpdatePin()
    {
        pinItem.Checked = TopMost;
        tips.SetToolTip(pin, TopMost ? "取消置顶" : "保持置顶");
        pin.Invalidate();
    }

    private bool ConfirmLogin(QuotaSnapshot target, string email)
    {
        if (login == null || login.IsCancellationRequested || IsDisposed) return false;
        bool duplicate = !String.IsNullOrEmpty(email) && Array.Exists(accounts, other =>
            other.id != target.id && String.Equals(other.email, email, StringComparison.OrdinalIgnoreCase));
        bool mismatch = target.label.Contains("@") && !String.Equals(target.label, email, StringComparison.OrdinalIgnoreCase);
        if (duplicate || mismatch || String.IsNullOrEmpty(email) || target.code == "unauthorized")
        {
            string warning = String.IsNullOrEmpty(email) ? "暂时无法确认浏览器登录的邮箱。" :
                duplicate ? "这个邮箱已用于另一个账号，继续后可能重复显示。" :
                mismatch ? "浏览器登录的邮箱和 DSH 账号名称不同。" : "将更新此账号的授权。";
            string detail = "\n\nDSH 账号　" + target.label + "\n登录邮箱　" + (email ?? "未获取到");
            if (MessageBox.Show(this, warning + detail + "\n\n仍要将本次授权保存到这一行吗？",
                "确认授权账号", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2)
                != DialogResult.Yes) return false;
        }
        if (login.IsCancellationRequested) return false;
        savingLogin = true;
        SetStatus("正在保存授权…", Violet);
        ApplyLayout();
        return true;
    }

    private async Task StartLoginAsync(QuotaSnapshot target)
    {
        if (login != null || target == null || !target.NeedsLogin || IsDisposed) return;
        if (request != null) request.Cancel();
        refreshTimer.Stop();
        loginId = target.id;
        var current = new CancellationTokenSource(TimeSpan.FromMinutes(7));
        login = current;
        refresh.Enabled = accountButton.Enabled = false;
        SetStatus("请在浏览器中确认登录邮箱并授权", Amber);
        ApplyLayout();
        QuotaReply result;
        try { result = await authorize(target, email => ConfirmLogin(target, email), current.Token); }
        catch { result = null; }
        bool cancelled = current.IsCancellationRequested;
        current.Dispose();
        login = null;
        loginId = null;
        savingLogin = false;
        if (IsDisposed) return;
        refresh.Enabled = accountButton.Enabled = true;
        ApplyLayout();
        refreshTimer.Start();
        if (result != null && (result.code == "authorized" || result.code == "changed"))
        {
            await RefreshAsync();
            if (!IsDisposed && result.code == "changed") SetStatus(result.message, Amber);
        }
        else SetStatus(cancelled ? "已取消授权" : result == null ? "授权失败，请重试" : result.message, Amber);
    }

    private async Task RefreshAsync()
    {
        if (login != null || IsDisposed || (request != null && !request.IsCancellationRequested)) return;
        var current = new CancellationTokenSource();
        request = current;
        string view = settings.AccountView;
        refreshTimer.Stop();
        refreshTimer.Start();
        refresh.Enabled = false;
        SetStatus("正在刷新…", Violet);
        try
        {
            QuotaReply reply;
            try { reply = await Task.Run(() => fetch(view, current.Token)); }
            catch (OperationCanceledException) { return; }
            catch { reply = null; }
            if (IsDisposed || current != request || current.IsCancellationRequested) return;
            ShowReply(reply);
        }
        finally
        {
            if (request == current)
            {
                request = null;
                if (!IsDisposed && login == null) refresh.Enabled = true;
            }
            current.Dispose();
        }
    }

    private void SetStatus(string text, Color color)
    {
        status.Text = text;
        status.Tag = color;
        tips.SetToolTip(status, text);
        Invalidate();
    }

    private void ShowReply(QuotaReply reply)
    {
        if (reply == null || reply.rows == null || reply.rows.Length == 0)
        {
            bool temporary = reply == null || reply.code == "unavailable";
            if (temporary && displayed.Length > 0)
                SetStatus("刷新失败  ·  保留上次读数", Amber);
            else
            {
                displayed = new QuotaSnapshot[0];
                accounts = new AccountInfo[0];
                SetStatus(reply == null ? "刷新失败，请检查 DSH 和网络" : reply.message, Amber);
            }
        }
        else
        {
            // Keep the menu useful when switching between previously viewed
            // accounts. Never apply an old email to a newly queried row.
            foreach (AccountInfo account in reply.accounts)
            {
                if (Array.Exists(reply.rows, row => row.id == account.id)) continue;
                var known = Array.Find(accounts, old => old.id == account.id && old.label == account.label);
                if (known != null) account.email = known.email;
            }
            accounts = reply.accounts;
            if (settings.AccountView != reply.view)
            {
                settings.AccountView = reply.view;
                page = 0;
                SaveSettings();
            }
            int failures = 0;
            long lastUpdate = 0;
            foreach (var item in reply.rows)
            {
                if (item.message == null)
                {
                    lastUpdate = Math.Max(lastUpdate, item.fetchedAt);
                    continue;
                }
                failures++;
                if (item.code != "unavailable") continue;
                // A transient failure may reuse this exact account's last reading only.
                var prior = Array.Find(displayed, row => row.id == item.id && row.label == item.label &&
                    (String.IsNullOrEmpty(item.email) || item.email == row.email) && row.fetchedAt > 0);
                if (prior == null) continue;
                item.fiveHour = prior.fiveHour;
                item.weekly = prior.weekly;
                item.fetchedAt = prior.fetchedAt;
                item.message = "刷新失败 · 上次 " + LocalTime(item.fetchedAt);
            }
            displayed = reply.rows;
            if (failures == 0) SetStatus("更新于 " + LocalTime(lastUpdate), Mint);
            else if (displayed.Length == 1) SetStatus(displayed[0].message, Amber);
            else SetStatus("已更新 " + (displayed.Length - failures) + "/" + displayed.Length + " 个账号", Amber);
        }
        ApplyLayout();
        if (!resizing && dragControl == null) Location = ClampPosition(Location);
    }

    private static string LocalTime(long timestamp)
    {
        return DateTimeOffset.FromUnixTimeMilliseconds(timestamp).ToLocalTime().ToString("HH:mm:ss");
    }

    private void UpdateReadouts()
    {
        foreach (PlanRow row in rows)
        {
            if (row.loginButton != null) continue;
            SetWindow(row.fivePercent, row.fiveReset, row.data == null ? null : row.data.fiveHour);
            SetWindow(row.weekPercent, row.weekReset, row.data == null ? null : row.data.weekly);
        }
        Invalidate();
    }

    private void SetWindow(Label percent, Label reset, QuotaWindow quota)
    {
        percent.Text = quota == null ? "—" : quota.percent.ToString("0.#", CultureInfo.InvariantCulture) + "%";
        if (quota != null && quota.percent > 0 && quota.percent < 0.1) percent.Text = "<0.1%";
        if (quota != null && quota.percent < 100 && quota.percent > 99.9) percent.Text = ">99.9%";
        percent.ForeColor = quota != null && quota.percent <= 10 ? Amber : Bright;
        DateTimeOffset time;
        if (quota == null || !DateTimeOffset.TryParse(quota.resetsAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out time))
        {
            reset.Text = "";
            tips.SetToolTip(reset, "");
            return;
        }
        TimeSpan remaining = time - DateTimeOffset.Now;
        reset.Text = remaining.TotalSeconds <= 0 ? "已到重置时间" : FormatRemaining(remaining) + "后重置";
        tips.SetToolTip(reset, "重置时间  " + time.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss"));
    }

    private static string FormatRemaining(TimeSpan remaining)
    {
        int minutes = Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes));
        if (minutes >= 1440) return (minutes / 1440) + " 天 " + (minutes % 1440 / 60) + " 小时";
        if (minutes >= 60) return (minutes / 60) + " 小时 " + (minutes % 60) + " 分";
        return minutes + " 分钟";
    }

    protected override void OnPaintBackground(PaintEventArgs args)
    {
        if (HasPicture && ClientSize.Width > 0 && ClientSize.Height > 0)
            wallpaper.Paint(args.Graphics, ClientSize, settings.ImageTransparency, Background);
        else base.OnPaintBackground(args);
    }

    protected override void OnPaint(PaintEventArgs args)
    {
        base.OnPaint(args);
        var g = args.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.ScaleTransform(scale, scale);
        using (var border = new Pen(HasPicture ? Color.FromArgb(64, 243, 242, 255) : Line))
        using (var outline = Rounded(new RectangleF(0.5f, 0.5f, LayoutWidth - 1, layoutHeight - 1), 19))
        {
            g.DrawPath(border, outline);
            foreach (PlanRow row in rows)
            {
                int line = row.top - (row.name == null ? 0 : NameHeight);
                g.DrawLine(border, 21, line, LayoutWidth - 21, line);
                if (row.loginButton != null) continue;
                DrawBar(g, row.top + 33, row.data == null ? null : row.data.fiveHour, Violet);
                DrawBar(g, row.top + 72, row.data == null ? null : row.data.weekly, Mint);
            }
        }
        var iconBounds = new RectangleF(21, 16, 26, 26);
        GraphicsState original = g.Save();
        using (var mask = Rounded(iconBounds, 6)) g.SetClip(mask);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(emblem, iconBounds);
        g.Restore(original);
        using (var indicator = new SolidBrush(status.Tag is Color ? (Color)status.Tag : Violet))
            g.FillEllipse(indicator, 22, layoutHeight - 26, 6, 6);
        g.ResetTransform();
    }

    private void DrawBar(Graphics g, int y, QuotaWindow quota, Color color)
    {
        int width = LayoutWidth - 42;
        var bounds = new RectangleF(21, y, width, 5);
        using (var bar = Rounded(bounds, 2.5f))
        using (var track = new SolidBrush(HasPicture ? Color.FromArgb(155, 16, 18, 41) : Line))
        {
            g.FillPath(track, bar);
            if (quota == null || quota.percent <= 0) return;
            float availableWidth = Math.Max(3f, (float)(width * Math.Min(100, quota.percent) / 100));
            if (HasPicture) color = color == Violet ? Color.FromArgb(190, 169, 255) : Color.FromArgb(103, 234, 206);
            using (var available = Rounded(new RectangleF(bounds.X, bounds.Y, availableWidth, bounds.Height), Math.Min(availableWidth / 2, 2.5f)))
            using (var fill = new SolidBrush(quota.percent <= 10 ? Amber : color)) g.FillPath(fill, available);
        }
    }

    private static void DrawGlyph(Graphics g, char symbol, Color color)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var pen = new Pen(color, 1.55f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
        {
            if (symbol == 'x') { g.DrawLine(pen, 9, 9, 19, 19); g.DrawLine(pen, 19, 9, 9, 19); }
            else if (symbol == '<' || symbol == '>')
            {
                int d = symbol == '<' ? 3 : -3;
                g.DrawLines(pen, new[] { new Point(14 + d, 9), new Point(14 - d, 14), new Point(14 + d, 19) });
            }
            else if (symbol == 'r')
            {
                g.DrawArc(pen, 8, 8, 12, 12, 22, 292);
                g.DrawLines(pen, new[] { new PointF(20, 7.5f), new PointF(20, 12), new PointF(15.5f, 12) });
            }
            else
            {
                g.DrawLines(pen, new[] { new Point(10, 8), new Point(18, 8), new Point(16, 10), new Point(16, 13),
                    new Point(19, 16), new Point(9, 16), new Point(12, 13), new Point(12, 10), new Point(10, 8) });
                g.DrawLine(pen, 14, 16, 14, 21);
            }
        }
    }

    private static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = radius * 2;
        path.AddArc(r.Left, r.Top, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && emblem != null) emblem.Dispose();
        if (disposing && wallpaper != null) wallpaper.Dispose();
    }

    private static WidgetSettings LoadSettings(string path)
    {
        try
        {
            var value = new JavaScriptSerializer().Deserialize<WidgetSettings>(File.ReadAllText(path)) ?? new WidgetSettings();
            value.Zoom = LimitZoom(value.Zoom);
            value.ImageTransparency = Math.Max(0, Math.Min(85, value.ImageTransparency));
            value.WindowTransparency = Math.Max(0, Math.Min(50, value.WindowTransparency));
            return value;
        }
        catch { return new WidgetSettings(); }
    }

    private void SaveSettings()
    {
        settings.X = Left;
        settings.Y = Top;
        settings.HasPosition = true;
        settings.Pinned = TopMost;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath));
            string temporary = settingsPath + ".tmp";
            File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(settings), Encoding.UTF8);
            if (File.Exists(settingsPath)) File.Replace(temporary, settingsPath, null);
            else File.Move(temporary, settingsPath);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
