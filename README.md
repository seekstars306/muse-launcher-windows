# Muse Launcher for Windows · Muse 登录器 Windows 版

<p align="center">
  <a href="#简体中文">简体中文</a> · <a href="#english">English</a>
</p>

<p align="center">
  <a href="https://github.com/seekstars306/muse-launcher-windows/releases/tag/v1.3.0"><img src="https://img.shields.io/badge/Release-v1.3.0-blue" alt="Release v1.3.0"></a>
  <img src="https://img.shields.io/badge/Windows-x64%20WPF%20%2B%20WebView2-0078D6" alt="Windows WPF + WebView2">
  <img src="https://img.shields.io/badge/.NET-8.0%20Self--Contained-512BD4" alt=".NET 8">
  <img src="https://img.shields.io/badge/Language-%E4%B8%AD%E6%96%87%20%7C%20English-purple" alt="Bilingual">
</p>

---

<a id="简体中文"></a>
## 简体中文

安卓版 [muse-launcher](https://github.com/seekstars306/muse-launcher) 的 Windows 版，基于 WPF + Microsoft Edge WebView2，直接加载 muse.ai 网页版。每个账号使用独立的用户数据目录，Cookie 和网页存储不共用。

> **v1.3.0**：[下载正式版](https://github.com/seekstars306/muse-launcher-windows/releases/tag/v1.3.0)。重磅新增**合并会话（联合工作组）**：将多个账号合为一个统一入口，支持**周额最优先自动无感切号**（绝不偷偷扣余额，全员周额用尽才弹窗确认是否消耗余额）、**跨号图文与 250MB 视频无缝续聊**（双缓冲切换 + 原生风格上下文缝合 + 临时媒体自动清理）、**统一原生对话列表**（支持新旁聊/已有旁聊直接打开，成员变更导致的失效会话可见并可一键恢复）、**工作组全配置与普通账号齐平**，并优化侧栏 `⋯` 菜单防截断及极简顶栏（共享区默认隐藏、可在全局设置按需开启）。**⚠️ 提示：合并会话功能经初步测试，使用过程中如遇任何问题，欢迎提交 Issue 反馈。**

### 下载与运行

- [运行包：MuseLauncher-win-x64-v1.3.0.zip](https://github.com/seekstars306/muse-launcher-windows/releases/download/v1.3.0/MuseLauncher-win-x64-v1.3.0.zip)（首次安装使用完整包；后续版本支持应用内**轻量升级包**一键原地升级，无需重新下载完整包）
- 升级前退出旧版（应用内点击「立即升级」会自动下载校验升级包、关闭旧进程、替换文件并重启；失败时自动回滚）。如需手动备份，数据位于 `%APPDATA%\MuseLauncher` 和 `%LOCALAPPDATA%\MuseLauncher`。
- 解压 Windows x64 自包含包，运行 `MuseLauncher.exe`；不需要单独安装 .NET，仍需要 Microsoft [WebView2 Evergreen Runtime](https://go.microsoft.com/fwlink/p/?LinkId=2124703)。
- 添加账号后在 muse.ai 页面登录。服务端可能使会话失效，本程序不保证账号永不掉登录。
- 左侧头像条和展开账号列表可切换账号（当前账号带左侧高亮指示条）；展开列表与网页左右并列，不覆盖 WebView2 原生窗口。展开后按住头像或账号名称上下拖动，可调整顺序；顺序自动保存，窄头像栏和导出文件同步采用该顺序。
- 侧栏与抽屉支持一键切换日间 / 夜间模式，实时同步到 muse.ai 网页无需刷新；抽屉底部提供统一「全局设置」入口，集中管理**外观主题、界面语言（跟随系统 / 简体中文 / English）、4 档自动审批助手、主任务面板开关、默认下载目录、加密凭证迁移**及 GitHub Releases 检查更新（自动复用账号代理）。
- 设置可修改名称、头像、标签、代理及创建独立桌面快捷方式；头像支持 PNG/JPG/BMP/GIF 图片，保存采用草稿，失败时不污染正在使用的配置。
- 普通新窗口外链自动由系统默认浏览器打开，登录认证页留在应用内；跳离 muse.ai 时顶部自动显示「← 返回 Muse / 后退 / 在浏览器打开」导航栏。
- 搜索按名称和标签过滤。`F11` 切换全屏；`Esc` 收起列表或退出全屏；展开列表可完全隐藏，鼠标移入窗口左边缘或按 `Ctrl+Shift+B` 恢复。
- 默认最多保留 4 个浏览器会话，后台闲置超过 3 分钟的账号会自动挂起降低内存占用（自动避开正在语音通话或下载中的账号），切回秒恢复；超出上限时淘汰会真实销毁控件和代理隧道，但保留账号目录。
- 删除账号会先等待其浏览器释放、保存列表，再删除对应目录；目录被占用时明确提示并保留，不会悄悄拿给新账号。

### 加密凭证导入 / 导出

展开账号栏进入「全局设置 → 加密凭证导入 / 导出」，或在空账号界面选择「从加密文件导入账号」。导出全部账号时设置至少 8 个字符的密码，生成 `.musecred` 文件；导入时输入同一密码。

- 包含名称、文字/图片头像、标签、完整代理配置（包括代理用户名和密码），以及 `muse.ai` 及其子域的 Cookie。
- 导入始终追加新账号并分配新 ID，同名也不覆盖本机账号和当前选择。恢复失败的登录态明确提示重新登录，账号资料和代理仍会保留。
- 文件使用 PBKDF2-HMAC-SHA256（600,000 次迭代）和 AES-256-GCM 认证加密。密码不保存，忘记后无法找回；文件与密码应分开保管。

### 每账号不同代理

每个有代理的账号拥有单独的本机监听端口和单独的上游配置：

```text
账号 A 的 WebView2 → 127.0.0.1:随机端口 A → 上游代理 A
账号 B 的 WebView2 → 127.0.0.1:随机端口 B → 上游代理 B
```

| 协议 | 示例 | 认证 |
|---|---|---|
| HTTP | `http://user:password@gateway.example:8000` | Basic 上游代理认证；无账密也可 |
| HTTPS 代理 | `https://user:password@gateway.example:443` | 先验证上游 TLS 证书，再认证/CONNECT |
| SOCKS5 | `socks5://user:password@gateway.example:1080` | 桥接实现 SOCKS5/RFC 1929 username/password；无认证也可 |
| 本机 HTTP | `127.0.0.1:7897` | 默认补 HTTP 协议 |

- 密码中的 `@`、`/`、`#` 等 URI 特殊字符需要百分号编码；测活与浏览器共用同一本机桥接实现。
- 代理留空表示跟随系统网络；配置变化后安全销毁旧环境并重建，保留账号目录与登录数据。

### 数据和恢复

| 数据 | 位置 |
|---|---|
| 账号配置 | `%APPDATA%\MuseLauncher\accounts.json` |
| 自定义头像 | `%APPDATA%\MuseLauncher\Avatars\` |
| 文件级滚动备份 | `%APPDATA%\MuseLauncher\accounts.json.bak` |
| 每账号 Cookie、网页存储 | `%LOCALAPPDATA%\MuseLauncher\Profiles\acct_N\` |
| 运行日志 | `%LOCALAPPDATA%\MuseLauncher\log.txt` |

### 测试与构建

```bash
dotnet restore MuseLauncher.sln
dotnet test tests/MuseLauncher.Core.Tests -c Release
dotnet build MuseLauncher.sln -c Release
dotnet publish src/MuseLauncher -c Release -r win-x64 --self-contained true -o publish/release-win-x64
python3 scripts/pack_patch.py publish/release-win-x64 1.2.1 publish/MuseLauncher-win-x64-v1.2.1-patch.zip
```

### 隐私和限制

- 本程序是网页启动器，不是反检测、指纹隔离或服务条款规避工具。
- 运行日志不包含代理密码或 cookie 值；与 muse.ai 官方无关，请遵守目标服务条款及当地法律法规。

---

<a id="english"></a>
## English

Windows desktop edition of [muse-launcher](https://github.com/seekstars306/muse-launcher), built with **WPF + Microsoft Edge WebView2** for `muse.ai`. Each account runs in its own isolated user data directory with separate cookies, storage, and optional per-account proxy.

> **v1.3.0**: [Download Release](https://github.com/seekstars306/muse-launcher-windows/releases/tag/v1.3.0). Introduces **Merged Sessions (Workgroup)**: merge multiple isolated accounts into one unified entry with **weekly-quota-first silent auto-handoff** (never silently spends paid balance while any member has weekly quota; prompts once only when all weekly quotas are exhausted), **cross-account image & 250 MB video continuation** with native-style context stitching and ephemeral media cleanup, **unified native conversation list** (accessible in both new and existing side chats, with visible unavailable badges and one-click recovery after member changes), full config parity, minimal top bar, and anti-truncation sidebar overflow menus. **Note: Merged Sessions has undergone preliminary testing — please report any issues via GitHub Issues.**

### Download & Run

- [Package: MuseLauncher-win-x64-v1.3.0.zip](https://github.com/seekstars306/muse-launcher-windows/releases/download/v1.3.0/MuseLauncher-win-x64-v1.3.0.zip) (full package for first-time install; subsequent upgrades use lightweight **in-app patch packages** with SHA-256 verification and automatic rollback, no need to re-download the full zip)
- In-app **Upgrade Now** automatically downloads the patch package, verifies checksums, replaces files after exit, and relaunches. User data lives separately under `%APPDATA%\MuseLauncher` and `%LOCALAPPDATA%\MuseLauncher`.
- Extract the self-contained Windows x64 zip and run `MuseLauncher.exe` (no separate .NET install needed; requires Microsoft [WebView2 Evergreen Runtime](https://go.microsoft.com/fwlink/p/?LinkId=2124703)).

### Key Features

- **Merged Sessions / Workgroup (v1.3.0 · Preliminarily Tested)**: Combine ≥2 accounts into one unified workspace with weekly-first silent auto-switching, balance-protection confirmation dialog, cross-account image/video continuation, unified native chat list with unavailable-thread badges & recovery, and full per-group configuration (avatar, name, proxy, tags, shortcuts).
- **Isolated Multi-Account Profiles**: Each account has an independent WebView2 user data folder (`Profiles\acct_N`), drag-to-reorder sidebar, search by name/tag, custom image avatars (PNG/JPG/BMP/GIF), and per-account desktop shortcuts.
- **Multi-Language Support (v1.2.1)**: Switch **System / 简体中文 / English** live in **Global Settings**; newly created/rebuilt WebView2 sessions also follow the selected browser locale (`zh-CN` / `en-US`).
- **Per-Account Local Proxy Bridge**: Each proxied account runs its own loopback bridge supporting `http`, `https` (with TLS cert verification), and `socks5` (RFC 1929 auth), with one-click Clash port detection and end-to-end HTTPS proxy testing.
- **Dark / Light Theme Sync**: One-click toggle synced live with `muse.ai` pages.
- **Unified Global Settings**: Centralizes Appearance, Language, 4-level Auto-Approve Assistant (L0–L3, off by default), optional cross-account Task Board (off by default), default download folder, encrypted credential migration, and GitHub Releases updater (reuses account proxy).
- **Encrypted Credential Migration (`.musecred`)**: Export/import all accounts (profiles, avatars, proxies, and `muse.ai` cookies) using PBKDF2-HMAC-SHA256 (600,000 iterations) + AES-256-GCM. Import always appends without overwriting existing local accounts.
- **Memory & Idle Management**: Keeps up to 4 active WebView2 sessions and suspends idle background sessions after 3 minutes (skipping active voice calls, downloads, or running tasks).
- **Shortcuts**: `F11` fullscreen, `Esc` collapse drawer / exit fullscreen, `Ctrl+Shift+B` hide/show sidebar.

### Build & Test

Requires .NET 8 SDK (supports cross-building WPF on Linux/macOS; running WebView2 requires Windows):

```bash
dotnet restore MuseLauncher.sln
dotnet test tests/MuseLauncher.Core.Tests -c Release
dotnet build MuseLauncher.sln -c Release
dotnet publish src/MuseLauncher -c Release -r win-x64 --self-contained true -o publish/release-win-x64
python3 scripts/pack_patch.py publish/release-win-x64 1.2.1 publish/MuseLauncher-win-x64-v1.2.1-patch.zip
```

### Privacy & Disclaimer

- Personal web launcher for `muse.ai`, not an anti-detect or ToS-evasion tool, and not affiliated with Meta / `muse.ai`.
- Logs never contain proxy passwords or cookie values. Please comply with the target service's Terms of Service and local laws.

---

## 🔗 Links / 相关链接

- [Muse Launcher for Android](https://github.com/seekstars306/muse-launcher) — Android WebView Multi-Profile launcher / 安卓版
- [LINUX DO](https://linux.do/) — Community & feedback / 交流与反馈社区
