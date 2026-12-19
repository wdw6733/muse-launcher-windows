# pmo-client · PMO 编排客户端

纯标准库，Python 3.9+。两个文件：

- `pmo_client.py` —— `/v1` RPC CLI（派单 / 查询 / 裁决 / 直投），内置跨语言签名自检
- `planner.py` —— 用任意 OpenAI 兼容大模型做任务 DAG 规划，再派单并汇总

## 先自检

```bash
python pmo_client.py selftest
# selftest OK（canonical + HMAC 与 C# 端逐字节一致）
```

签名口径必须先对上，否则服务端会回 `400 invalid-signature`。若失败，说明 `TaskEnvelopeCodec.Canonical`
与 `pmo_client.canonical()` 有字段顺序/转义差异，按两边注释核对。

## 定位令牌与密钥

默认读登录器的编排目录：

| 平台 | 目录 |
|---|---|
| Windows | `%APPDATA%\MuseLauncher\Orchestration` |
| macOS | `~/Library/Application Support/MuseLauncher/Orchestration` |
| Linux | `$XDG_CONFIG_HOME/MuseLauncher/Orchestration` |

也可以用 `--orchestration-dir`、`MUSE_ORCHESTRATION_DIR`、`--token`、`--key-file` 显式指定。
首次配置可以直接 `python pmo_client.py key` 把密钥和令牌拉回来（需要已有令牌）。

## 常用命令

```bash
# 环境
export PMO_BASE_URL=http://127.0.0.1:47615

python pmo_client.py health
python pmo_client.py accounts

# 派单
python pmo_client.py submit --intent "整理本周公众号选题" --to acct-3
python pmo_client.py submit --intent "抓 B 站无人直播清单" --input limit=50 --input url=https://[TARGET]
python pmo_client.py fanout --intent "同一任务并行" --to acct-1,acct-2,acct-3

# 跟踪
python pmo_client.py list --state blocked
python pmo_client.py watch --interval 2
python pmo_client.py show <task_id>

# 裁决
python pmo_client.py approve <task_id>
python pmo_client.py reject  <task_id>
python pmo_client.py retry   <task_id>
python pmo_client.py cancel  <task_id>

# 调试直投（不入账，不走签名）
python pmo_client.py inject --account acct-3 --text "回一句话：收到"
```

## 用别的大模型当 PMO 大脑

```bash
export PMO_LLM_BASE=https://api.example.com/v1
export PMO_LLM_KEY=sk-xxx
export PMO_LLM_MODEL=deepseek-chat

python planner.py --goal "把 8 个账号的公众号选题定下来并落到选题表" --dry-run
python planner.py --goal "..." --out report.json
```

`planner.py` 的动作顺序：

1. 拉 `/v1/accounts` 拿可用账号
2. LLM 按 `PLAN_SYSTEM` 输出 `{"tasks":[{id,intent,needs,capability,inputs}]}`
3. 拓扑排序，把上游结果塞进下游 `inputs.upstream`
4. 逐个 `submit`，轮询 `/v1/tasks/{id}` 到终态
5. LLM 汇总成简报（`--no-report` 可跳过）

## 在自己的代码里用

```python
from pmo_client import Client

client = Client("http://127.0.0.1:47615", token="<从 pmo.token 读>", key=b"<从 pmo.key 解码>")
envelope = {
    "v": 1, "task_id": "t-hello", "from": "PMO", "to": "acct-3",
    "capability": ["chat.send", "chat.read"],
    "intent": "把今天的选题列成 10 条",
    "inputs": {}, "budget": {"max_seconds": 600, "max_tokens": 60000, "max_calls": 40},
    "deadline": 0, "idempotency_key": "hello-1",
}
status, body = client.submit(envelope)      # 202 + 任务详情
print(body["task_id"])
```

`deadline` 为 `0` 表示不设截止；正式环境建议给一个。

## 注意

- `inputs` 的键请用 ASCII/数字：C# 端按 UTF-16 序排序，Python 按码位排序，非 BMP 字符做键会出现签名不一致
- `intent` 里不要放控制字符（换行没问题）；两侧对 `U+2028/U+2029` 的处理不保证一致
- 一个 `task_id` 只能提交一次；要重跑用新的 `idempotency_key` 或直接 `retry`