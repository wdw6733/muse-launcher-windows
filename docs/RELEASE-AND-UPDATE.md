# 发版与更新

主打路线：**GitHub Actions 云端打包 → Release → 客户端自己提醒你 → 点一下装增量包**。
本地不需要 build，不需要手动替换文件。

## 整条链路

```
push 到 main（改 src/ tests/ scripts/）
   │
   ├─ GitHub Actions（windows-latest）
   │    1. 读 csproj 的 InformationalVersion 作为版本
   │    2. 跑 Core 回归测试
   │    3. dotnet publish -r win-x64 --self-contained
   │    4. 打全量包  muse-launcher-windows.zip
   │    5. 拉上一版 Release 的全量包 → 逐文件 SHA256 差分
   │       → MuseLauncher-win-x64-patch-from-<旧>-to-<新>.zip（通常几百 KB）
   │    6. gh release create/upload（全量 + 增量）
   │
   └─ 客户端
        每 24h（或手动点检查更新）拉 latest release
        → 有新版本：侧栏/抽屉红点 + 提醒
        → 点「下载安装包」：优先增量包
        → 增量包不适用/损坏：自动改用全量包
        → 解压 → 覆盖 → 重启，失败用 .bak 回滚
```

## 增量包怎么做的（真差分，不是文件名白名单）

`scripts/make-patch.ps1`：

1. 遍历当前发布目录和上一版目录，逐文件算 SHA256
2. 只打包「新增 + 内容变化」的文件
3. 记录「上一版有、这版没有」的路径到删除清单
4. 写 `patch-manifest.json`：

```json
{
  "target_version": "1.3.1",
  "base_version": "1.3.0",
  "full": false,
  "deleted": ["System.Xml.XPath.dll"],
  "files": [
    {"path": "MuseLauncher.dll", "size": 442380, "sha256": "441a99..."},
    {"path": "MuseLauncher.exe", "size": 170508, "sha256": "6f3659..."}
  ]
}
```

实测（本仓库 1.3.0 基线，改 2 个文件 + 新增 1 个 + 删 1 个）：

```
变化 3 个文件 / 未变 476 个 / 删除 1 个
压缩后 261 KB（全量解压后 168,936 KB）
```

即 **0.15%** 的体积。

## 客户端怎么选包

`AppUpdateHelper.ParseReleaseJson` 同时记住增量包和全量包：

| 场景 | 选中 | 回退 |
|---|---|---|
| 资产名 `patch-from-<当前版本>-to-<新版>` | 增量包 | 全量包（下载/解压/版本校验任一失败自动切换） |
| 资产名没有 `patch-from-`（老命名 `...-patch.zip`） | 仅同主次版本内用增量 | 跨次版本走全量 |
| 当前版本 ≠ 清单 `base_version` | 全量包 | — |
| 增量包里没有 `MuseLauncher.exe` | 允许（本次没改主程序） | — |
| 全量包里没有 `MuseLauncher.exe` | 直接判坏包 | — |

版本比较用数值语义：`1.3` 与 `1.3.0` 视为同一版本，避免 tag 写法差异让增量包白白失效。

## 安全边界

- 清单里所有路径必须是相对路径，`..`、绝对路径、盘符、控制字符一律丢
- 删除清单在 PowerShell 脚本里二次校验（含 `..` 或 `:` 的跳过），只删安装目录内的文件
- 增量包 `target_version` 必须与 Release tag 一致，否则拒绝（防错配半更新）
- 覆盖完成后才执行删除，删除失败不影响启动
- 任何覆盖失败：`.bak` 回滚 + 启动旧版

## 版本号只有一个来源

`src/MuseLauncher/MuseLauncher.csproj` 的 `<InformationalVersion>` 决定：

- 侧栏显示的 `v{版本}`
- 客户端比较用的「当前版本」
- Actions 打出的 tag（`v{版本}`）与增量包名（`patch-from-{当前}-to-{版本}`）
- `build.ps1` 手工出包时的 zip 名

**每次发版必须 bump 这四行**（`Version` / `AssemblyVersion` / `FileVersion` / `InformationalVersion`）。版本没变的话，Release 会被覆盖上传，客户端不会提示更新。

## 提醒行为

- 启动 3 秒后自动检查（24 小时内不重复），有新版本点亮侧栏 + 抽屉红点
- 手动「检查更新」：有新版本直接弹更新窗口，没有则提示已是最新
- 更新窗口显示版本行、包大小、`增量` 标记与 Release 说明

## 本地还有一条备用路

不依赖 GitHub 时：`build.ps1` 出包 → 客户端「全局设置 → 本地安装包」选 zip。
它和自动更新走同一个 `UpdateApplier`，增量清单同样生效（把增量 zip 给它也能装，只要 base 对得上）。

## 升级后保留什么

| 数据 | 位置 | 升级影响 |
|---|---|---|
| 账号列表、设置 | `%APPDATA%\MuseLauncher\accounts.json` | 保留 |
| 头像 | `%APPDATA%\MuseLauncher\Avatars\` | 保留 |
| 编排：令牌/密钥/账本/策略 | `%APPDATA%\MuseLauncher\Orchestration\` | 保留 |
| 各账号 Cookie / 网页存储 | `%LOCALAPPDATA%\MuseLauncher\Profiles\acct_N\` | 保留 |
| 程序文件 | 解压目录 | 被覆盖（增量只写变化文件） |

## 发版前检查清单

- [ ] 四个版本号字段都 bump 了
- [ ] `release-notes.md` 写清这一版的变化
- [ ] `dotnet test tests/MuseLauncher.Core.Tests -c Release` 全绿
- [ ] push 后在 Actions 里确认：全量包、增量包都上传成功
- [ ] 旧版客户端点「检查更新」，确认版本行显示 `增量 · xxx KB`
- [ ] 装完 `%APPDATA%\MuseLauncher\Orchestration` 还在，PMO 令牌仍可用