# OpenDesign 可用额度浮窗

在 Windows 桌面查看多个 OpenDesign 账号的 **5 小时和 7 天剩余额度**。每个账号按邮箱区分，进度条越长，可用额度越多。浮窗每 60 秒更新一次，剩余 10% 及以下时以橙色提醒。

浮窗不占用 Alt+Tab 切换列表或任务栏。双击系统托盘图标即可找回浮窗。

**[下载 Windows 独立版 v2.0.0](https://github.com/liang666-g/opendesign-balance-widget/releases/download/v2.0.0/OpenDesignWidget-2.0.0-Windows.zip)** · [版本说明](https://github.com/liang666-g/opendesign-balance-widget/releases/tag/v2.0.0)

<img src="docs/preview.png" width="368" alt="三个模拟账号的邮箱、可用额度和重置倒计时">

*预览图使用模拟数据。*

## 首次使用

1. 在 Windows 10 或 11 上解压下载包，双击 `OpenDesignWidget.exe`。浮窗直接连接 OpenDesign，无需安装 DSH、插件或 Node.js。
2. 点击 **去授权**。默认浏览器会打开 [OpenDesign 官网](https://open-design.ai/) 的设备授权页。登录要查看的账号，核对邮箱后批准授权。
3. 返回浮窗查看邮箱、剩余额度和重置倒计时。下次打开会自动读取本机保存的授权。首次从旧版切换时，请为每个账号单独授权一次。

## 管理账号

点击标题栏的账号菜单，或右键浮窗或托盘图标后打开 **选择账号**。

| 操作 | 方法 |
| --- | --- |
| 添加其他账号 | 点击「添加账号…」。官网询问「使用此账号继续？」时，选择「使用其他账号」，登录新账号并授权 |
| 查看全部 | 选择「同时显示全部账号」。每页最多显示 4 个账号 |
| 只查一个账号 | 选择对应邮箱 |
| 更新授权 | 使用「重新授权」选择邮箱，或点击失效账号旁的「重新授权」 |
| 移除账号 | 在「移除账号」下选择邮箱并确认。仅删除本机浮窗的授权副本 |

授权期间可以点击 **取消授权** 停止等待。若提示账号已添加，请重新点击「添加账号…」，在官网选「使用其他账号」。重新授权时若登录了其他账号，浮窗会保留原有授权。请在 5 分钟内完成确认，超时后可重试。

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

- 浮窗通过 OpenDesign 设备授权接口获取控制密钥，读取账号邮箱、当前工作区和套餐额度。密码只在官网输入。浮窗不读取浏览器 Cookie，也不读取或修改 DSH 的账号数据。
- 邮箱和控制密钥用 Windows DPAPI 按当前用户加密，保存在 `%LOCALAPPDATA%\OpenDesignBalanceWidget\accounts.dat`。请勿分享这个文件。使用其他 Windows 用户或电脑时请重新授权。移除本地账号不会撤销官网授权。
- 窗口设置与自选图片分别保存在同目录的 `window.json` 和 `background.img`。启用登录自启后，同目录还会保存程序副本。
- 套餐缺少对应时间窗口时显示「—」。刷新暂时失败时，浮窗会标明保留的上次读数。授权失效时请重新授权。若没有生效的套餐，请先在官网确认当前工作区。
- 官网接口或授权流程发生变化时，可能需要更新浮窗。

## 从源码构建和测试

在项目根目录打开 PowerShell。构建脚本使用 .NET Framework 4.8 自带的 C# 编译器，生成包含图标和插画的单文件 `bin\OpenDesignWidget.exe`。

```powershell
powershell.exe -NoProfile -File .\build-widget.ps1
powershell.exe -NoProfile -File .\tests\run.ps1
```

构建时可用 `-HeaderIcon .\my-icon.png` 指定左上角图标。测试使用模拟接口、虚拟账号和隔离设置，预览图在 `test-output` 中生成。

## 项目来源

基于 [miletovo/opendesign-balance-widget](https://github.com/miletovo/opendesign-balance-widget) 开发。设备授权和额度字段参考了 [dsh-cost-meter](https://github.com/Han-1413141/dsh-cost-meter) 的实现。
