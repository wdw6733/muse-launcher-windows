# Muse Launcher for Windows · Muse 登录器 Windows 版

<p align="center">
  <a href="#简体中文">简体中文</a> · <a href="#english">English</a>
</p>

<p align="center">
  <a href="https://github.com/seekstars306/muse-launcher-windows/releases/tag/v1.2.1"><img src="https://img.shields.io/badge/Release-v1.2.1-blue" alt="Release v1.2.1"></a>
  <img src="https://img.shields.io/badge/Windows-x64%20WPF%20%2B%20WebView2-0078D6" alt="Windows WPF + WebView2">
  <img src="https://img.shields.io/badge/.NET-8.0%20Self--Contained-512BD4" alt=".NET 8">
  <img src="https://img.shields.io/badge/Language-%E4%B8%AD%E6%96%87%20%7C%20English-purple" alt="Bilingual">
</p>

---

<a id="简体中文"></a>
## 简体中文

安卓版 [muse-launcher](https://github.com/seekstars306/muse-launcher) 的 Windows 版，基于 WPF + Microsoft Edge WebView2，直接加载 muse.ai 网页版。每个账号使用独立的用户数据目录，Cookie 和网页存储不共用。

> **v1.2.1**：[下载正式版](https://github.com/seekstars306/muse-launcher-windows/releases/tag/v1.2.1)。新增**多语言支持**（全局设置实时切换「跟随系统 / 简体中文 / English」，无需重启，并同步 WebView2 网页语言）、中英双语 README，包含 v1.2.0 全部核心能力（统一全局设置弹窗、4 档自动审批助手、可选跨账号主任务面板及资源深度减负），全部核心回归测试通过。

### 下载与运行

- [运行包：MuseLauncher-win-x64-v1.2.1.zip](https://github.com/seekstars306/muse-launcher-windows/releases/download/v1.2.1/MuseLauncher-win-x64-v1.2.1.zip)
- 升级前退出旧版，并备份 `%APPDATA%\MuseLauncher` 和 `%LOCALAPPDATA%\MuseLauncher`。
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

### PMO 编排（单入口派单，多账号执行）

侧栏 → 全局设置 → **PMO 编排服务** 打开后，登录器在本机 `127.0.0.1:<端口>` 暴露 `/v1` RPC：
外部 PMO（任意 OpenAI 兼容大模型或脚本）只对接这一个入口，任务被写进**每个工人账号自己的输入框**再提交，
因此不存在"跨账号命令工人不认"的问题。

- **签名 + 令牌双门禁**：Bearer 令牌防本机其他进程乱派单，`task_id/intent/capability/budget` 全部进 HMAC-SHA256 签名口径
- **能力白名单 + 预算 + 截止时间**：越界直接 `403`，超时自动中断判 `failed`
- **审批三级收敛**：自动审批助手 → `policy.json` 规则引擎（命中 allow 自动放行 / deny 直接停 / 其余升级）→ `blocked` 队列等一次批量裁决
- **账本可回放**：`ledger.jsonl` 追加写，重启把中断任务放回队列
- **状态机**：`queued → running → done / failed / blocked / cancelled / rejected`，`blocked` 可 `approve` 再入队

配套客户端在 `pmo-client/`（纯标准库）：

```bash
python pmo_client.py selftest
python pmo_client.py submit --intent "整理本周公众号选题" --to acct-3
python pmo_client.py fanout --intent "同一任务并行" --to acct-1,acct-2
python pmo_client.py watch
python pmo_client.py approve <task_id>
```

完整协议、策略文件、故障排查见 [docs/PMO-ORCHESTRATION.md](docs/PMO-ORCHESTRATION.md)。

### 数据和恢复

| 数据 | 位置 |
|---|---|
| 账号配置 | `%APPDATA%\MuseLauncher\accounts.json` |
| 自定义头像 | `%APPDATA%\MuseLauncher\Avatars\` |
| 文件级滚动备份 | `%APPDATA%\MuseLauncher\accounts.json.bak` |
| 每账号 Cookie、网页存储 | `%LOCALAPPDATA%\MuseLauncher\Profiles\acct_N\` |
| 运行日志 | `%LOCALAPPDATA%\MuseLauncher\log.txt` |

### 更新方式

两条都只需在客户端点两下：

- **检查更新**（主力路径）：Actions 在云端打包并发布 Release，客户端启动后自动检查（每 24 小时一次）并点亮红点提醒；点「下载安装包」优先装**增量包**——逐文件 SHA256 差分，通常几百 KB 而不是几十 MB；增量不适用或损坏时自动回退全量包。
- **本地安装包**（备用）：全局设置 → 「本地安装包」→ 选 zip，走同一套覆盖/回滚逻辑。

账号、设置、`Orchestration`（令牌/密钥/账本）与各账号浏览器档案都在 `AppData`，升级只覆盖程序文件。
发版细节见 [docs/RELEASE-AND-UPDATE.md](docs/RELEASE-AND-UPDATE.md)。

### 测试与构建

```bash
dotnet restore MuseLauncher.sln
dotnet test tests/MuseLauncher.Core.Tests -c Release
dotnet build MuseLauncher.sln -c Release
dotnet publish src/MuseLauncher -c Release -r win-x64 --self-contained true -o publish/release-win-x64
```

### 隐私和限制

- 本程序是网页启动器，不是反检测、指纹隔离或服务条款规避工具。
- 运行日志不包含代理密码或 cookie 值；与 muse.ai 官方无关，请遵守目标服务条款及当地法律法规。

---

<a id="english"></a>
## English

Windows desktop edition of [muse-launcher](https://github.com/seekstars306/muse-launcher), built with **WPF + Microsoft Edge WebView2** for `muse.ai`. Each account runs in its own isolated user data directory with separate cookies, storage, and optional per-account proxy.

> **v1.2.1**: [Download Release](https://github.com/seekstars306/muse-launcher-windows/releases/tag/v1.2.1). Adds **multi-language support** (switch between **System / 简体中文 / English** live in Global Settings without restarting, synced with WebView2 browser locale) and bilingual README, along with unified Global Settings, 4-level Auto-Approve Assistant, optional cross-account Task Board, and encrypted credential migration.

### Download & Run

- [Package: MuseLauncher-win-x64-v1.2.1.zip](https://github.com/seekstars306/muse-launcher-windows/releases/download/v1.2.1/MuseLauncher-win-x64-v1.2.1.zip)
- Before upgrading, exit the previous version and back up `%APPDATA%\MuseLauncher` and `%LOCALAPPDATA%\MuseLauncher`.
- Extract the self-contained Windows x64 zip and run `MuseLauncher.exe` (no separate .NET install needed; requires Microsoft [WebView2 Evergreen Runtime](https://go.microsoft.com/fwlink/p/?LinkId=2124703)).

### Key Features

- **Isolated Multi-Account Profiles**: Each account has an independent WebView2 user data folder (`Profiles\acct_N`), drag-to-reorder sidebar, search by name/tag, custom image avatars (PNG/JPG/BMP/GIF), and per-account desktop shortcuts.
- **Multi-Language Support (v1.2.1)**: Switch **System / 简体中文 / English** live in **Global Settings**; newly created/rebuilt WebView2 sessions also follow the selected browser locale (`zh-CN` / `en-US`).
- **Per-Account Local Proxy Bridge**: Each proxied account runs its own loopback bridge supporting `http`, `https` (with TLS cert verification), and `socks5` (RFC 1929 auth), with one-click Clash port detection and end-to-end HTTPS proxy testing.
- **Dark / Light Theme Sync**: One-click toggle synced live with `muse.ai` pages.
- **Unified Global Settings**: Centralizes Appearance, Language, 4-level Auto-Approve Assistant (L0–L3, off by default), optional cross-account Task Board (off by default), default download folder, encrypted credential migration, and GitHub Releases updater (reuses account proxy).
- **Encrypted Credential Migration (`.musecred`)**: Export/import all accounts (profiles, avatars, proxies, and `muse.ai` cookies) using PBKDF2-HMAC-SHA256 (600,000 iterations) + AES-256-GCM. Import always appends without overwriting existing local accounts.
- **Memory & Idle Management**: Keeps up to 4 active WebView2 sessions and suspends idle background sessions after 3 minutes (skipping active voice calls, downloads, or running tasks).
- **Shortcuts**: `F11` fullscreen, `Esc` collapse drawer / exit fullscreen, `Ctrl+Shift+B` hide/show sidebar.

### PMO Orchestration (single entry point, multi-account execution)

Enable **Global Settings → PMO Orchestration** to expose a loopback `/v1` RPC on `127.0.0.1:<port>`.
An external PMO (any OpenAI-compatible model or plain script) talks to that single entry point; each task is
written into the target worker's **own composer** and submitted there — so "another account told me to do it"
is no longer a thing the worker can refuse.

- **Token + HMAC gate**: bearer token blocks unrelated local processes, and `task_id/intent/capability/budget` all
  participate in the HMAC-SHA256 canonical signature (byte-identical across languages)
- **Capability whitelist, budget, deadline**: out-of-scope requests get `403`; over-budget tasks are stopped and failed
- **Three-tier approval convergence**: Auto-Approve assistant → `policy.json` rule engine (allow / deny / escalate)
  → `blocked` queue for one-shot batch decisions
- **Replayable ledger**: append-only `ledger.jsonl`; interrupted tasks are requeued on restart

Client tools live in `pmo-client/` (stdlib only). Full protocol and troubleshooting:
[docs/PMO-ORCHESTRATION.md](docs/PMO-ORCHESTRATION.md).

### Updating

Both paths are two clicks inside the client:

- **Check for updates** (main path): Actions builds and publishes the Release in the cloud; the client auto-checks every 24 hours and shows a red dot. Installing prefers the **delta package** — a per-file SHA256 diff that is usually a few hundred KB instead of tens of MB — and falls back to the full package automatically when the delta does not apply or is corrupt.
- **Local package** (fallback): Global Settings → *Local package* → pick a zip; same deploy/rollback path.

Accounts, settings, the `Orchestration` folder (token/key/ledger) and per-account browser profiles all live under `AppData`; only program files are replaced.
Release pipeline details: [docs/RELEASE-AND-UPDATE.md](docs/RELEASE-AND-UPDATE.md).

### Build & Test

Requires .NET 8 SDK (supports cross-building WPF on Linux/macOS; running WebView2 requires Windows):

```bash
dotnet restore MuseLauncher.sln
dotnet test tests/MuseLauncher.Core.Tests -c Release
dotnet build MuseLauncher.sln -c Release
dotnet publish src/MuseLauncher -c Release -r win-x64 --self-contained true -o publish/release-win-x64
```

### Privacy & Disclaimer

- Personal web launcher for `muse.ai`, not an anti-detect or ToS-evasion tool, and not affiliated with Meta / `muse.ai`.
- Logs never contain proxy passwords or cookie values. Please comply with the target service's Terms of Service and local laws.

---

## 🔗 Links / 相关链接

- [Muse Launcher for Android](https://github.com/seekstars306/muse-launcher) — Android WebView Multi-Profile launcher / 安卓版
- [LINUX DO](https://linux.do/) — Community & feedback / 交流与反馈社区
