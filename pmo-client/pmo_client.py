#!/usr/bin/env python3
"""PMO 客户端（Muse Launcher 编排服务 /v1 RPC）。

只依赖标准库。做三件事：
1. 复刻 C# 的任务信封规范化字节串（跨语言签名必须逐字节一致）
2. 用本机 pmo.token / pmo.key 调 /v1/* 接口
3. 给一个可以直接用的 CLI：health / accounts / submit / list / show / watch / approve / reject / cancel / retry / inject / policy

用法：
    python pmo_client.py selftest
    python pmo_client.py health
    python pmo_client.py submit --intent "把 B 站无人直播素材整理成清单" --to acct-3
    python pmo_client.py watch
"""

from __future__ import annotations

import argparse
import hashlib
import hmac
import json
import os
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from pathlib import Path
from typing import Any, Iterable

DEFAULT_PORT = 47615
SIGN_SCHEME = "hmac-sha256:"
DEFAULT_KEY = bytes(range(1, 33))  # selftest 基准密钥（与 C# 测试同源）

# ---------------------------------------------------------------------------
# 规范化 JSON：逐字节对齐 TaskEnvelopeCodec.Canonical（Utf8JsonWriter +
# JavaScriptEncoder.UnsafeRelaxedJsonEscaping）。字段顺序固定，缺省值也写出。
# ---------------------------------------------------------------------------

_ESCAPES = {
    '"': '\\"',
    "\\": "\\\\",
    "\n": "\\n",
    "\r": "\\r",
    "\t": "\\t",
    "\b": "\\b",
    "\f": "\\f",
}


def _esc(value: str) -> str:
    out = ['"']
    for ch in value:
        mapped = _ESCAPES.get(ch)
        if mapped is not None:
            out.append(mapped)
            continue
        code = ord(ch)
        if code < 0x20:
            out.append("\\u%04X" % code)
        else:
            out.append(ch)
    out.append('"')
    return "".join(out)


def _num(value: Any, default: int = 0) -> int:
    try:
        return int(value)
    except (TypeError, ValueError):
        return default


def canonical(envelope: dict[str, Any]) -> str:
    caps = envelope.get("capability") or []
    inputs = envelope.get("inputs") or {}
    budget = envelope.get("budget") or {}
    parent = envelope.get("parent")
    to = envelope.get("to")
    task_id = str(envelope.get("task_id") or "")
    idem = str(envelope.get("idempotency_key") or "") or task_id

    parts = [
        '"v":%d' % _num(envelope.get("v", 1), 1),
        '"task_id":%s' % _esc(task_id),
        '"parent":%s' % ("null" if parent in (None, "") else _esc(str(parent))),
        '"from":%s' % _esc(str(envelope.get("from") or "PMO")),
        '"to":%s' % ("null" if to in (None, "") else _esc(str(to))),
        '"capability":[%s]' % ",".join(_esc(str(c)) for c in caps),
        '"intent":%s' % _esc(str(envelope.get("intent") or "")),
        '"inputs":{%s}'
        % ",".join(
            "%s:%s" % (_esc(str(k)), _esc(str(inputs[k])))
            for k in sorted(inputs, key=lambda s: str(s))
        ),
        '"budget":{"max_seconds":%d,"max_tokens":%d,"max_calls":%d}'
        % (
            _num(budget.get("max_seconds", 600), 600),
            _num(budget.get("max_tokens", 60000), 60000),
            _num(budget.get("max_calls", 40), 40),
        ),
        '"deadline":%d' % _num(envelope.get("deadline", 0)),
        '"idempotency_key":%s' % _esc(idem),
    ]
    return "{" + ",".join(parts) + "}"


def sign(envelope: dict[str, Any], key: bytes) -> str:
    mac = hmac.new(key, canonical(envelope).encode("utf-8"), hashlib.sha256).hexdigest()
    return SIGN_SCHEME + mac


def verify(envelope: dict[str, Any], key: bytes) -> bool:
    signature = str(envelope.get("sig") or "")
    if not signature.lower().startswith(SIGN_SCHEME):
        return False
    return hmac.compare_digest(signature.lower(), sign(envelope, key).lower())


# ---------------------------------------------------------------------------
# 本机密钥/令牌定位
# ---------------------------------------------------------------------------


def orchestration_dir(explicit: str | None = None) -> Path:
    if explicit:
        return Path(explicit).expanduser()
    env = os.environ.get("MUSE_ORCHESTRATION_DIR")
    if env:
        return Path(env).expanduser()
    if os.name == "nt":
        base = Path(os.environ.get("APPDATA") or Path.home() / "AppData" / "Roaming")
    elif sys.platform == "darwin":
        base = Path.home() / "Library" / "Application Support"
    else:
        base = Path(os.environ.get("XDG_CONFIG_HOME") or Path.home() / ".config")
    return base / "MuseLauncher" / "Orchestration"


def read_text_file(path: Path, what: str) -> str:
    try:
        return path.read_text(encoding="utf-8").strip()
    except FileNotFoundError:
        raise SystemExit(
            f"找不到{what}：{path}\n"
            "先在登录器「全局设置 → PMO 编排服务」里打开开关，或用 --orchestration-dir 指定目录。"
        ) from None


class Client:
    def __init__(self, base_url: str, token: str, key: bytes | None = None, timeout: float = 20.0):
        self.base_url = base_url.rstrip("/")
        self.token = token
        self.key = key
        self.timeout = timeout

    # -- HTTP --
    def request(self, method: str, path: str, payload: Any = None) -> tuple[int, Any]:
        url = self.base_url + path
        data = None
        headers = {"Authorization": "Bearer " + self.token, "Accept": "application/json"}
        if payload is not None:
            data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
            headers["Content-Type"] = "application/json; charset=utf-8"
        req = urllib.request.Request(url, data=data, headers=headers, method=method)
        try:
            with urllib.request.urlopen(req, timeout=self.timeout) as response:
                body = response.read().decode("utf-8", "replace")
                return response.status, _decode(body)
        except urllib.error.HTTPError as error:
            body = error.read().decode("utf-8", "replace")
            return error.code, _decode(body)
        except urllib.error.URLError as error:
            raise SystemExit(f"连接 {url} 失败：{error.reason}") from None

    # -- 高层动作 --
    def health(self) -> dict[str, Any]:
        return self.request("GET", "/v1/health")[1]

    def accounts(self) -> list[dict[str, Any]]:
        return self.request("GET", "/v1/accounts")[1].get("accounts", [])

    def submit(self, envelope: dict[str, Any]) -> tuple[int, Any]:
        if self.key is None:
            raise SystemExit("提交任务需要签名密钥（pmo.key）")
        signed = dict(envelope)
        signed["sig"] = sign(envelope, self.key)
        return self.request("POST", "/v1/tasks", signed)

    def list_tasks(self, state: str | None = None, limit: int = 50) -> list[dict[str, Any]]:
        query = {"limit": str(limit)}
        if state:
            query["state"] = state
        status, body = self.request("GET", "/v1/tasks?" + urllib.parse.urlencode(query))
        if status != 200:
            raise SystemExit(f"查询失败：{status} {body}")
        return body.get("tasks", [])

    def task(self, task_id: str) -> dict[str, Any]:
        return self.request("GET", "/v1/tasks/" + urllib.parse.quote(task_id))[1]

    def action(self, task_id: str, action: str, decision: str = "allow") -> tuple[int, Any]:
        return self.request("POST", f"/v1/tasks/{urllib.parse.quote(task_id)}/{action}",
                            {"decision": decision})

    def inject(self, account: str, text: str) -> tuple[int, Any]:
        account_id = account[5:] if account.lower().startswith("acct-") else account
        return self.request("POST", f"/v1/accounts/{account_id}/inject", {"text": text})

    def policy(self) -> Any:
        return self.request("GET", "/v1/policy")[1]

    def reload_policy(self) -> tuple[int, Any]:
        return self.request("POST", "/v1/policy/reload", {})

    def fetch_key(self) -> tuple[int, Any]:
        return self.request("POST", "/v1/key", {})


def _decode(body: str) -> Any:
    try:
        return json.loads(body) if body else {}
    except json.JSONDecodeError:
        return body


# ---------------------------------------------------------------------------
# 任务构造
# ---------------------------------------------------------------------------


def build_envelope(args: argparse.Namespace) -> dict[str, Any]:
    task_id = args.task_id or ("t-" + uuid.uuid4().hex[:12])
    inputs: dict[str, str] = {}
    for pair in args.input or []:
        if "=" not in pair:
            raise SystemExit(f"--input 需要 k=v 形式：{pair}")
        key, value = pair.split("=", 1)
        inputs[key] = value
    caps = args.cap or ["chat.send", "chat.read"]
    return {
        "v": 1,
        "task_id": task_id,
        "parent": args.parent,
        "from": args.sender,
        "to": args.to,
        "capability": caps,
        "intent": args.intent,
        "inputs": inputs,
        "budget": {
            "max_seconds": args.budget_seconds,
            "max_tokens": args.budget_tokens,
            "max_calls": args.budget_calls,
        },
        "deadline": args.deadline or int((time.time() + args.ttl_seconds) * 1000),
        "idempotency_key": args.idempotency or task_id,
    }


# ---------------------------------------------------------------------------
# CLI
# ---------------------------------------------------------------------------


def _print(value: Any) -> None:
    if isinstance(value, (dict, list)):
        print(json.dumps(value, ensure_ascii=False, indent=2))
    else:
        print(value)


def _client(args: argparse.Namespace) -> Client:
    directory = orchestration_dir(args.orchestration_dir)
    token = args.token or os.environ.get("PMO_TOKEN")
    if not token:
        token = read_text_file(directory / "pmo.token", "编排令牌 pmo.token")
    key: bytes | None = None
    key_file = Path(args.key_file).expanduser() if args.key_file else directory / "pmo.key"
    if key_file.exists():
        import base64

        key = base64.b64decode(key_file.read_text(encoding="ascii").strip())
    return Client(args.base_url or f"http://127.0.0.1:{DEFAULT_PORT}", token, key)


def cmd_selftest(args: argparse.Namespace) -> int:
    envelope = {
        "v": 1,
        "task_id": "probe-1",
        "parent": None,
        "from": "PMO",
        "to": None,
        "capability": ["chat.send", "chat.read"],
        "intent": "把 B 站无人直播素材整理成清单",
        "inputs": {"limit": "50", "url": "https://muse.ai/x?a=1&b=2"},
        "budget": {"max_seconds": 600, "max_tokens": 60000, "max_calls": 40},
        "deadline": 4000000000000,
        "idempotency_key": "probe-key",
    }
    expected_canonical = (
        '{"v":1,"task_id":"probe-1","parent":null,"from":"PMO","to":null,'
        '"capability":["chat.send","chat.read"],'
        '"intent":"把 B 站无人直播素材整理成清单",'
        '"inputs":{"limit":"50","url":"https://muse.ai/x?a=1&b=2"},'
        '"budget":{"max_seconds":600,"max_tokens":60000,"max_calls":40},'
        '"deadline":4000000000000,"idempotency_key":"probe-key"}'
    )
    expected_sig = (
        "hmac-sha256:462d88a801fa3a1abc42d3d6fa4948e6bdf4a81925c8ceb564c006a90548674c"
    )
    ok = True
    if canonical(envelope) != expected_canonical:
        ok = False
        print("canonical 不一致：")
        print("  得到：" + canonical(envelope))
        print("  期望：" + expected_canonical)
    if sign(envelope, DEFAULT_KEY) != expected_sig:
        ok = False
        print("签名不一致：" + sign(envelope, DEFAULT_KEY))
    if not verify(dict(envelope, sig=expected_sig), DEFAULT_KEY):
        ok = False
        print("验签失败")
    print("selftest OK（canonical + HMAC 与 C# 端逐字节一致）" if ok else "selftest FAIL")
    return 0 if ok else 1


def cmd_health(args: argparse.Namespace) -> int:
    _print(_client(args).health())
    return 0


def cmd_accounts(args: argparse.Namespace) -> int:
    _print(_client(args).accounts())
    return 0


def cmd_submit(args: argparse.Namespace) -> int:
    client = _client(args)
    envelope = build_envelope(args)
    status, body = client.submit(envelope)
    if status >= 400:
        print(f"提交失败 {status}")
        _print(body)
        return 2
    if args.quiet:
        print(body.get("task_id", ""))
        return 0
    _print(body)
    return 0


def cmd_fanout(args: argparse.Namespace) -> int:
    client = _client(args)
    targets = [t for t in (args.to or "").split(",") if t.strip()]
    if not targets:
        raise SystemExit("--to 至少给一个账号（acct-1,acct-2）")
    submitted = []
    for target in targets:
        args.to = target.strip()
        envelope = build_envelope(args)
        status, body = client.submit(envelope)
        submitted.append({"to": args.to, "status": status, "task": body})
    _print(submitted)
    return 0


def cmd_list(args: argparse.Namespace) -> int:
    tasks = _client(args).list_tasks(args.state, args.limit)
    if args.json:
        _print(tasks)
        return 0
    for task in tasks:
        envelope = task.get("envelope") or {}
        print(f"{task['state']:<9} {task['task_id']:<20} acct={task.get('account')} "
              f"{(envelope.get('intent') or '')[:60]}")
    print(f"-- {len(tasks)} 条")
    return 0


def cmd_show(args: argparse.Namespace) -> int:
    _print(_client(args).task(args.task_id))
    return 0


def cmd_watch(args: argparse.Namespace) -> int:
    client = _client(args)
    seen: dict[str, str] = {}
    print("监听任务状态变化（Ctrl+C 退出）…")
    try:
        while True:
            for task in client.list_tasks(args.state, args.limit):
                task_id = task["task_id"]
                state = task["state"]
                if seen.get(task_id) == state:
                    continue
                seen[task_id] = state
                stamp = time.strftime("%H:%M:%S")
                extra = task.get("result") or task.get("blocked") or task.get("error") or ""
                print(f"[{stamp}] {state:<9} {task_id:<20} acct={task.get('account')} {str(extra)[:80]}")
            if args.once:
                return 0
            time.sleep(args.interval)
    except KeyboardInterrupt:
        return 0


def _action_command(args: argparse.Namespace) -> int:
    client = _client(args)
    if args.command == "approve":
        status, body = client.action(args.task_id, "approve", "allow")
    elif args.command == "reject":
        status, body = client.action(args.task_id, "reject", "deny")
    elif args.command == "cancel":
        status, body = client.action(args.task_id, "cancel")
    else:
        status, body = client.action(args.task_id, "retry")
    if status >= 400:
        print(f"失败 {status}")
    _print(body)
    return 0 if status < 400 else 2


def cmd_inject(args: argparse.Namespace) -> int:
    status, body = _client(args).inject(args.account, args.text)
    _print(body)
    return 0 if status < 400 else 2


def cmd_policy(args: argparse.Namespace) -> int:
    _print(_client(args).policy())
    return 0


def cmd_reload_policy(args: argparse.Namespace) -> int:
    _print(_client(args).reload_policy()[1])
    return 0


def cmd_key(args: argparse.Namespace) -> int:
    _print(_client(args).fetch_key()[1])
    return 0


def build_parser() -> argparse.ArgumentParser:
    common = argparse.ArgumentParser(add_help=False)
    common.add_argument("--base-url", help="默认 http://127.0.0.1:47615")
    common.add_argument("--token", help="Bearer 令牌（默认读 Orchestration/pmo.token）")
    common.add_argument("--key-file", help="签名密钥文件（默认 Orchestration/pmo.key）")
    common.add_argument("--orchestration-dir", help="Orchestration 数据目录")

    parser = argparse.ArgumentParser(description="Muse Launcher PMO 客户端")
    sub = parser.add_subparsers(dest="command", required=True)

    sub.add_parser("selftest", parents=[common], help="验证跨语言签名口径").set_defaults(func=cmd_selftest)
    sub.add_parser("health", parents=[common], help="引擎与账号概览").set_defaults(func=cmd_health)
    sub.add_parser("accounts", parents=[common], help="账号列表").set_defaults(func=cmd_accounts)
    sub.add_parser("policy", parents=[common], help="当前审批策略").set_defaults(func=cmd_policy)
    sub.add_parser("reload-policy", parents=[common], help="重载 policy.json").set_defaults(func=cmd_reload_policy)
    sub.add_parser("key", parents=[common], help="取签名密钥/令牌").set_defaults(func=cmd_key)

    submit = sub.add_parser("submit", parents=[common], help="派一个任务")
    submit.add_argument("--intent", required=True)
    submit.add_argument("--to", help="指定账号：acct-3 或名字")
    submit.add_argument("--parent", help="父任务 ID")
    submit.add_argument("--sender", default="PMO")
    submit.add_argument("--cap", nargs="*", help="能力列表，默认 chat.send chat.read")
    submit.add_argument("--input", action="append", metavar="K=V")
    submit.add_argument("--budget-seconds", type=int, default=600)
    submit.add_argument("--budget-tokens", type=int, default=60000)
    submit.add_argument("--budget-calls", type=int, default=40)
    submit.add_argument("--ttl-seconds", type=int, default=1800)
    submit.add_argument("--deadline", type=int, help="毫秒时间戳，优先于 --ttl-seconds")
    submit.add_argument("--task-id")
    submit.add_argument("--idempotency")
    submit.add_argument("--quiet", action="store_true", help="只输出 task_id")
    submit.set_defaults(func=cmd_submit)

    fanout = sub.add_parser("fanout", parents=[common], help="同一任务派给多个账号")
    fanout.add_argument("--intent", required=True)
    fanout.add_argument("--to", required=True, help="acct-1,acct-2")
    fanout.add_argument("--sender", default="PMO")
    fanout.add_argument("--cap", nargs="*")
    fanout.add_argument("--input", action="append", metavar="K=V")
    fanout.add_argument("--budget-seconds", type=int, default=600)
    fanout.add_argument("--budget-tokens", type=int, default=60000)
    fanout.add_argument("--budget-calls", type=int, default=40)
    fanout.add_argument("--ttl-seconds", type=int, default=1800)
    fanout.add_argument("--deadline", type=int)
    fanout.add_argument("--task-id")
    fanout.add_argument("--idempotency")
    fanout.add_argument("--parent")
    fanout.add_argument("--quiet", action="store_true")
    fanout.set_defaults(func=cmd_fanout)

    listing = sub.add_parser("list", parents=[common], help="任务列表")
    listing.add_argument("--state", help="queued/running/blocked/done/failed/cancelled/rejected")
    listing.add_argument("--limit", type=int, default=50)
    listing.add_argument("--json", action="store_true")
    listing.set_defaults(func=cmd_list)

    show = sub.add_parser("show", parents=[common], help="任务详情")
    show.add_argument("task_id")
    show.set_defaults(func=cmd_show)

    watch = sub.add_parser("watch", parents=[common], help="持续监听状态变化")
    watch.add_argument("--state")
    watch.add_argument("--limit", type=int, default=50)
    watch.add_argument("--interval", type=float, default=2.0)
    watch.add_argument("--once", action="store_true")
    watch.set_defaults(func=cmd_watch)

    for name, handler, text in (
        ("approve", _action_command, "放行被升级的任务"),
        ("reject", _action_command, "驳回被升级的任务"),
        ("cancel", _action_command, "取消任务（并中断生成）"),
        ("retry", _action_command, "重新入队失败/阻塞任务"),
    ):
        p = sub.add_parser(name, parents=[common], help=text)
        p.add_argument("task_id")
        p.set_defaults(func=handler)

    inject = sub.add_parser("inject", parents=[common], help="直接往某账号输入框投一段文本（调试）")
    inject.add_argument("--account", required=True)
    inject.add_argument("--text", required=True)
    inject.set_defaults(func=cmd_inject)

    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    return int(args.func(args))


if __name__ == "__main__":
    sys.exit(main())