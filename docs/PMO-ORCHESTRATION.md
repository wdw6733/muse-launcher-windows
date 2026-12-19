# PMO 编排：单入口派单，多账号执行

> 适用版本：v1.3.0+ · 代码位置 `src/MuseLauncher.Core/Orchestration/` + `src/MuseLauncher/MainWindow.Orchestration.cs`

## 1. 它到底解决了什么

**旧模式的问题**：8 个账号 = 8 个独立 webview 会话。你在 A 账号的聊天框里说"PMO，去派活"，B 账号看到的是**另一个账号发来的消息**，不是它当前会话里的用户输入，于是它等确认、装没看见，或者干脆问"你想让我做什么"。每条都要你本人再点一次。

**新模式**：PMO 不再是一个"账号"，而是一个**本机服务**。它把任务写进**每个工人自己的输入框**再提交。对工人而言，这就是本会话的用户指令 —— 跨账号权限问题在架构上被消掉了，不需要 Muse 服务端配合。

```
                    ┌────────────────────────────────────────────┐
                    │  PMO（任意 OpenAI 兼容大模型 + pmo-client）  │
                    │  规划 DAG / 签发信封 / 裁决升级              │
                    └───────────────┬────────────────────────────┘
                                    │  HTTP loopback（Bearer + HMAC）
                    ┌───────────────▼────────────────────────────┐
                    │  MuseLauncher · OrchestrationEngine        │
                    │  账本 / 策略 / 调度 / 审批代理              │
                    └───┬──────────────┬──────────────┬──────────┘
                        │              │              │
                  ┌─────▼────┐   ┌─────▼────┐   ┌─────▼────┐
                  │ webview  │   │ webview  │   │ webview  │   ← 各自独立 profile / 代理
                  │ Muse #1  │   │ Muse #2  │   │ Muse #8  │
                  └──────────┘   └──────────┘   └──────────┘
```

三段职责：

| 层 | 负责 | 不负责 |
|---|---|---|
| PMO（你的大模型/脚本） | 拆任务、签名、派单、汇总结果 | 碰不到任何浏览器 |
| 编排引擎（登录器内） | 验签、排队、挑账号、注入、判完成、裁决审批 | 不做业务规划 |
| 工人（Muse 账号） | 执行任务、输出 `[PMO-RESULT]` | 不知道也不需要知道谁派的 |

## 2. 开起来（3 步）

1. 侧栏 → **全局设置 → PMO 编排服务** → 打开开关，记下端口（默认 `47615`）。
2. 点 **复制令牌**（或读 `<Orchestration目录>/pmo.token`）。
3. PMO 侧指向 `http://127.0.0.1:47615`，`Authorization: Bearer <token>`。

数据目录（Windows）：

```
%APPDATA%\MuseLauncher\Orchestration\
  pmo.token      Bearer 令牌
  pmo.key        HMAC 签名密钥（base64，32B）
  policy.json    审批策略（首次自动生成，可编辑）
  ledger.jsonl   任务账本（追加式，重启回放）
```

> 令牌和密钥都是本机文件。拿到令牌 ≠ 能伪造任务：信封还要用 `pmo.key` 签 HMAC。两个文件都不要提交进仓库。

## 3. 任务信封

```json
{
  "v": 1,
  "task_id": "t-9f3c1a2b7d40",
  "parent": null,
  "from": "PMO",
  "to": "acct-3",
  "capability": ["chat.send", "chat.read"],
  "intent": "把 B 站无人直播素材整理成清单，落到 reports/bili.md",
  "inputs": {"limit": "50", "url": "https://[TARGET]"},
  "budget": {"max_seconds": 600, "max_tokens": 60000, "max_calls": 40},
  "deadline": 1766102400000,
  "idempotency_key": "bili-list-20261219",
  "sig": "hmac-sha256:...."
}
```

| 字段 | 说明 |
|---|---|
| `task_id` | 全局唯一，重复提交返回 409 |
| `to` | `acct-3` / `3` / 账号名；留空由调度器挑空闲账号 |
| `capability` | 能力白名单，前缀匹配（`chat` 覆盖 `chat.send`）；越界直接 403 |
| `intent` | 真正写进聊天框的正文 |
| `inputs` | 键值补充材料，按 key 排序进入签名口径 |
| `budget` | 硬上限：超时自动中断并判 failed |
| `deadline` | 毫秒时间戳；过期任务在派发前直接 rejected |
| `idempotency_key` | 重复提交且前一条未终结 → 409 `duplicate` |

**签名口径**（跨语言必须逐字节一致）：

- 规范化 JSON：固定字段顺序、不含 `sig`、空值写 `null`、`idempotency_key` 为空时用 `task_id`、`inputs` 按 key 排序、中文原样不转义
- `sig = "hmac-sha256:" + HMAC_SHA256(key, canonical_utf8).hex()`
- 现成实现：`src/MuseLauncher.Core/Orchestration/TaskEnvelope.cs`、`pmo-client/pmo_client.py`（`python pmo_client.py selftest` 可自检）

## 4. 工人侧协议（写进聊天框的正文）

```
[PMO-TASK t-9f3c1a2b7d40]
from: PMO | parent: ...
capability: chat.send, chat.read
budget: 600s / 60000 tokens / 40 calls
deadline: 2026-12-19 12:00:00
---
<intent 正文>
--- inputs ---
- limit: 50
---
执行约定：
1. 只处理上面这一个任务，不要追问"你想让我做什么"，直接开始。
2. ...
3. 成功：[PMO-RESULT]{"ok":true,"summary":"...","artifacts":[...]}[/PMO-RESULT]
   受阻：[PMO-BLOCKED]{"reason":"...","need":"..."}[/PMO-BLOCKED]
```

引擎从**最后一条助手消息**里抽这两个块（同一段出现多次以最后一次为准，缺闭合标记也能兜住）。

## 5. 状态机

```
            ┌──────── rejected（验签/能力/过期/容量拒绝）
            │
queued ─────┼──> running ──┬──> done
            │               ├──> failed（超时 / 注入失败 / ok:false / 页面不可用）
            └───────────────└──> blocked（审批升级 / 工人自己报 BLOCKED）
                                  │
                                  └── approve/retry ──> queued
```

| 状态 | 含义 | 怎么出来 |
|---|---|---|
| `queued` | 排队中 | — |
| `running` | 已注入，等回复 | — |
| `blocked` | 卡在需要人或审批，`approval` 字段带弹窗问题与选项 | `POST /v1/tasks/{id}/approve` / `retry` / `approve-all` |
| `done` | 有结构化结果 | — |
| `failed` | 失败，带 error | `retry` 可重试（attempts < 5） |
| `rejected` | 未执行就拒了 | — |
| `cancelled` | 主动取消，顺带中断生成 | — |

进程重启时 `running`/`blocked` 会被放回 `queued`；`attempts ≥ 3` 判 failed。

## 6. 三层"不用频繁点同意"

| 层 | 在哪里 | 作用 |
|---|---|---|
| L1 页面弹窗 | 既有「自动审批助手」L1–L3 | 直接在 DOM 上点「允许」，和编排无关也能用 |
| L2 策略引擎 | `policy.json` + `OrchestrationPolicy` | 命中 `allow` 就自动点、`deny` 直接停任务、其余升级 |
| L3 升级队列 | `blocked` 状态 | PMO 批量裁决，一次 `approve` 顶很多次点击 |

### 当前实现状态（v1.3.1）

| 层 | 状态 | 说明 |
|---|---|---|
| L1 结构约束 | ✅ | `TaskEnvelopeCodec` 硬校验；工人侧是提示词约定（网页改不了 system prompt） |
| L2 委托签名 | ✅ | HMAC-SHA256，跨语言逐字节一致 |
| L3 能力白名单 | ✅ | 入队 403 + 派发前二次校验；能力是"声明级"，工具执行不在客户端 |
| L4 预算与熔断 | ✅ | 时长硬超时、tokens 按回复长度估算（4 字符≈1 token）、calls 按快照次数（`MaxCalls × MaxSeconds/60`）、账号 60 秒限速 + 失败指数冷却（30s→15min） |
| L5 审批代理 | ✅ | 弹窗**问题+选项**喂给规则引擎按 `detail_regex` 裁决；allow 自动点、deny 停任务、escalate 进 blocked 并落 `approval` 详情；同一任务点满 6 次仍弹窗 → `approval-unresolved` 升级 |

`policy.json`（首次自动生成，可手改，改完 `POST /v1/policy/reload`）：

```json
{
  "require_signature": true,
  "allowed_capabilities": ["chat", "chat.send", "chat.read"],
  "rules": [
    {"action": "chat.send", "decision": "allow"},
    {"action": "approval.click", "decision": "deny", "detail_regex": "(?i)删除|转账|delete|transfer"},
    {"action": "approval.click", "decision": "allow"},
    {"action": "file.read", "decision": "allow", "path_prefix": "/work/"},
    {"action": "shell", "decision": "escalate"},
    {"action": "shell.destructive", "decision": "deny", "command_regex": "(?i)\\b(rm\\s+-rf|mkfs|dd\\s+if=)"},
    {"action": "network.fetch", "decision": "escalate"}
  ]
}
```

规则按顺序**首个命中生效**，`action` / `account` / `capability` 支持 `*` 通配；`path_prefix` 前缀匹配；`command_regex` 带 200ms 超时。

## 7. HTTP API

全部要求 `Authorization: Bearer <token>`；只监听 `127.0.0.1`。

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/v1/health` | 引擎版本、端口、任务计数、账号状态 |
| GET | `/v1/accounts` | 账号列表（登录态/会话/忙碌/URL） |
| POST | `/v1/tasks` | 派单（body 为信封 JSON，必须带 `sig`） |
| GET | `/v1/tasks?state=&limit=` | 任务列表（新的在前） |
| GET | `/v1/tasks/{task_id}` | 任务详情 |
| POST | `/v1/tasks/{id}/approve` | 放行（`{"decision":"allow"}`）→ 重新入队 |
| POST | `/v1/tasks/{id}/reject` | 驳回 |
| POST | `/v1/tasks/{id}/cancel` | 取消并中断生成 |
| POST | `/v1/tasks/{id}/retry` | 失败/阻塞重试 |
| POST | `/v1/tasks/approve-all` | 批量裁决：`{"decision":"allow","state":"blocked","limit":50}` |
| GET | `/v1/stats` | 自动放行/升级/拒绝计数、规则命中分布、被限速拦下次��� |
| POST | `/v1/accounts/{id}/inject` | 直投一段文本（调试，不入账） |
| GET | `/v1/policy` | 当前策略 JSON |
| POST | `/v1/policy/reload` | 重载 `policy.json` |
| POST | `/v1/key` | 取签名密钥与令牌（首次配置用） |

示例：

```bash
curl -s http://127.0.0.1:47615/v1/health -H "Authorization: Bearer $PMO_TOKEN"

curl -s -X POST http://127.0.0.1:47615/v1/accounts/3/inject \
  -H "Authorization: Bearer $PMO_TOKEN" -H "Content-Type: application/json" \
  -d '{"text":"回一句话：收到"}'
```

## 8. 客户端

`pmo-client/pmo_client.py`（纯标准库）：

```bash
python pmo_client.py selftest                 # 校验收发签名口径
python pmo_client.py health
python pmo_client.py submit --intent "整理本周公众号选题" --to acct-3 --input limit=20
python pmo_client.py fanout --intent "同一任务并行" --to acct-1,acct-2,acct-3
python pmo_client.py list --state blocked
python pmo_client.py watch                    # 滚动看状态变化
python pmo_client.py approve <task_id>
python pmo_client.py reject / cancel / retry <task_id>
```

`pmo-client/planner.py`（PMO 大脑，用别的大模型规划）：

```bash
export PMO_LLM_BASE=https://api.example.com/v1
export PMO_LLM_KEY=sk-xxx
export PMO_LLM_MODEL=deepseek-chat

python planner.py --goal "把 8 个账号的公众号选题定下来并落到选题表" --dry-run
python planner.py --goal "..." --out report.json
```

它做四件事：LLM 拆 DAG → 拓扑排序（依赖结果塞进下游 `inputs.upstream`）→ 轮询到终态 → LLM 写简报。

## 9. 运维

- 日志 tag：`MusePMO`（在 `%LOCALAPPDATA%\MuseLauncher\log.txt`），含派单/点击/错误分类
- 账本：`ledger.jsonl` 追加写，超过 6000 行自动压缩成快照
- 关闭开关 = 停服务 + 清内存活动表；队列留在账本里，下次打开继续
- 端口冲突：改端口会停旧实例再起新实例（设置窗口「应用端口」）

## 10. 故障排查

| 现象 | 先看 | 处理 |
|---|---|---|
| `composer-not-found` | 页面是否真的在 `muse.ai` 聊天页 | 让账号先打开一个对话；输入框选择器按 `ComposerScript` 顶部常量调 |
| 注入成功但没提交 | `composer_left > 0` | 发送按钮文案不匹配时引擎会派发 Enter；页面改版后调 `RE_SEND` |
| 任务常年 `running` | `budget.max_seconds` | 超时会自动中断判 failed；Muse 侧限流时把预算调大 |
| 一直 `blocked: approval-required` | `policy.json` 的 `approval.click` | 改成 `allow`，或 `approve` 放行一次 |
| `403 capability-denied` | 信封的 `capability` | 加进 `allowed_capabilities` 或改成 `chat.*` |
| `400 invalid-signature` | `pmo.key` 是否被重建 | 用 `/v1/key` 重新同步；`selftest` 自检 |
| 结果为空 | 工人没按协议输出 | 引擎会在「文本变化 + 空闲 + 8 秒」后按纯文本收；提示词里加强协议要求 |
| 任务卡在 `approval-unresolved` | 弹窗点了 6 次还在 | 页面弹窗类型没被 `PendingRequestDetector` 识别，或 policy 该 deny；用 `/v1/tasks/{id}` 看 `approval` 详情 |
| 账号一直不接任务 | 失败冷却中 | `GET /v1/health` 的 `cooling_accounts` 给出剩余毫秒；重启引擎或等冷却结束 |

## 11. 已知边界

1. **DOM 依赖**：注入/完成判定靠启发式选择器（输入框、发送按钮、最后一条助手消息）。Muse 前端大改版时需要更新 `ComposerScript` 顶部常量，逻辑不用动。
2. **结构化结果靠提示词**：模型可能不吐 `[PMO-RESULT]`，引擎有纯文本兜底，但质量取决于工人。
3. **并发上限**：默认同时跑 3 个账号（`OrchestrationEngine` 构造参数），登录器最多常驻 6 个 webview。账号越多越要控并发，否则频繁淘汰会话。
4. **一个账号同时只跑一个任务**：避免同一聊天框互相覆盖输入。
5. **账本是单机文件**：多开登录器实例会各自一套 Orchestration 目录，不要共用。