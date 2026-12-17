# OpenDesign 可用额度浮窗

在 Windows 桌面查看多个 OpenDesign 账号的 **5 小时和 7 天剩余额度**。每个账号按邮箱区分，进度条越长，可用额度越多。浮窗每 60 秒更新一次，剩余 10% 及以下时以橙色提醒。

浮窗不占用 Alt+Tab 切换列表或任务栏。双击系统托盘图标即可找回浮窗。

**[下载 Windows 便携版 v1.4.1](https://github.com/liang666-g/opendesign-balance-widget/releases/download/v1.4.1/OpenDesignWidget-1.4.1-Windows.zip)** · [查看发布说明](https://github.com/liang666-g/opendesign-balance-widget/releases/latest)

<img src="docs/preview.png" width="368" alt="三个模拟账号的邮箱、可用额度和重置倒计时">

*预览图使用模拟数据。*

## 开始使用

1. 在 Windows 10 或 11 上安装 DeepSeek Harness（DSH）桌面版和 [dsh-cost-meter 插件](https://github.com/Han-1413141/dsh-cost-meter)。插件需安装在 `desktop` 配置中。本版已在 DSH Desktop `0.2.2-rc.5` 和插件 `1.9.118` 上测试。
2. 打开 **DSH → 设置 → 费用 → 额度 → OpenDesign**，启用 OpenDesign 卡片。
3. 下载上方的 Windows 便携版，解压后双击 `OpenDesignWidget.exe`。已有授权的账号会自动加载。首次使用时，点击对应行的 **去授权**，核对浏览器中登录的邮箱并批准。
4. 授权完成后浮窗自动刷新。平时可以直接启动浮窗，保留 DSH 和插件即可。

也可以退出 DSH 后，用桌面端提供的命令安装插件。

```powershell
dsh plugin --profile desktop add dsh-cost-meter
```

## 查看多个账号

在 DSH 的 OpenDesign 卡片中输入新账号名称，点击 **添加账号**。回到浮窗按 **F5**，打开顶部账号菜单，选择 **同时显示全部账号**，逐行授权。

| 账号菜单 | 查询范围 |
| --- | --- |
| 跟随 DSH 显示设置（默认） | 当前选中的账号和勾选为同时显示的账号 |
| 同时显示全部账号 | 所有已配置的 OpenDesign 账号，按屏幕空间分页，每页最多 4 个 |
| 邮箱或账号名 | 只查询选中账号，保留 DSH 的原有选择 |

账号名称是 DSH 中的标签。实际授权取决于浏览器登录的账号。两者不一致、邮箱重复、邮箱无法确认或需要更新已有授权时，浮窗会提示核对。选择「否」不会写入本地凭据。授权失效时可在对应行点击 **重新授权**。

## 外观与操作

右键浮窗或托盘图标，选择 **背景设置 → 更换背景图片…**。支持 JPG、JPEG、PNG 和 BMP。图片按比例铺满窗口，超出的部分自动裁切。可以随时切回内置插画、纯色背景或上次选择的图片。

- **图片透明度** 默认为 55%。调低时图片更明显，调高时文字更突出。
- **窗口透明度** 默认为 5%。调高后可以看到更多桌面，文字也会变淡。设为 0% 可关闭透视效果。

| 操作 | 方法 |
| --- | --- |
| 移动或缩放 | 拖动空白处或文字移动，拖动右下角调整大小 |
| 置顶 | 点击右上角图钉 |
| 刷新 | 按 F5 或点击圆形箭头 |
| 查看完整邮箱或重置时间 | 将鼠标停在邮箱或倒计时上 |
| 找回浮窗 | 双击 Windows 通知区域图标 |
| 登录自启 | 右键勾选「登录 Windows 时启动」 |
| 退出 | 点击右上角 × |

## 数据与排查

- 浮窗通过 DSH 凭据组件保存和读取查询授权。普通模型 API Key 不能用于查询套餐。只有默认账号时使用 DSH 配置的工作区，配置了命名账号后分别查询各自的当前工作区。
- 浮窗向 OpenDesign 查询邮箱与套餐使用情况，不单独请求钱包余额。邮箱获取失败时显示 DSH 账号名，套餐没有对应时间窗口时显示「—」。暂时无法联网时，浮窗会标明保留的上次读数。
- 窗口设置保存在 `%LOCALAPPDATA%\OpenDesignBalanceWidget\window.json`。同目录的 `background.img` 保存最近一张自选图片的本地副本。启用登录自启后，该目录还会保存启动副本。浮窗不会将邮箱、额度或授权凭据写入窗口设置。

## 从源码构建

在项目根目录打开 PowerShell。构建脚本使用 Windows 的 .NET Framework C# 编译器，将查询脚本、图标和插画嵌入 `bin\OpenDesignWidget.exe`。

```powershell
powershell.exe -NoProfile -File .\build-widget.ps1
```

可选参数 `-HeaderIcon .\my-icon.png` 可替换左上角图标，支持 PNG 和 JPEG。

### 离线测试

数据测试使用 Node.js 和本机安装的桌面插件。窗口测试使用模拟账号和独立设置，在 `test-output` 中生成预览图。

```powershell
node --test .\tests\quota.test.mjs
New-Item -Path .\test-output -ItemType Directory -Force | Out-Null
$framework = if ([Environment]::Is64BitOperatingSystem) { 'Framework64' } else { 'Framework' }
& "$env:WINDIR\Microsoft.NET\$framework\v4.0.30319\csc.exe" /nologo /target:exe /main:WidgetSmoke /codepage:65001 /reference:System.Web.Extensions.dll /win32icon:OpenDesignWidget.ico /win32manifest:OpenDesignWidget.manifest /resource:OpenDesignWidget-background.jpg,OpenDesignWidget.Background /out:test-output\WidgetSmoke.exe OpenDesignWidget.cs tests\WidgetSmoke.cs
if ($LASTEXITCODE -eq 0) { .\test-output\WidgetSmoke.exe }
```

## 项目来源

本项目基于 [miletovo/opendesign-balance-widget](https://github.com/miletovo/opendesign-balance-widget) 开发，复用 [dsh-cost-meter](https://github.com/Han-1413141/dsh-cost-meter) 的账号、额度解析和设备授权功能。
