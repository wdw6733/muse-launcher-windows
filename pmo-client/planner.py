#!/usr/bin/env python3
"""PMO 大脑：用任意 OpenAI 兼容端点（workbuddy / DSH / 其它）做规划，把目标拆成 DAG，
再通过 pmo_client 派给 Muse 工人账号，最后汇总。

流程：
    目标 ── LLM 规划 ──> [{id, intent, needs, capability, inputs}]
                              │
                        拓扑排序派单（pmo_client.Client.submit）
                              │
                        轮询 /v1/tasks 直到终态
                              │
                        LLM 汇总 ──> 报告

用法：
    export PMO_LLM_BASE=https://api.example.com/v1
    export PMO_LLM_KEY=sk-xxx
    export PMO_LLM_MODEL=deepseek-chat
    python planner.py --goal "把 8 个账号的公众号选题定下来并落到选题表" --dry-run
    python planner.py --goal "..." --orchestration-dir "%APPDATA%/MuseLauncher/Orchestration"
"""

from __future__ import annotations

import argparse
import json
import os
import time
import urllib.error
import urllib.request
import uuid

from pmo_client import Client, orchestration_dir, read_text_file

PLAN_SYSTEM = """你是 PMO 的任务规划器。把用户目标拆成可以交给独立执行节点（Muse 聊天工人）的任务 DAG。

规则：
- 每个任务必须是单节点可完成的原子动作，能独立写进一个聊天框并拿到结果。
- 任务之间用 needs 声明依赖（被依赖任务的结果会拼进下游任务的 inputs.upstream）。
- 每个任务给 capability：默认 ["chat.send","chat.read"]；需要更严格的边界就减少。
- 不要超过 8 个任务；能并行就并行（needs 相同即并行）。
- 只输出 JSON，不要解释，不要代码围栏。

输出格式：
{"tasks":[{"id":"t1","intent":"...","needs":[],"capability":["chat.send","chat.read"],"inputs":{"k":"v"}}]}
"""

REPORT_SYSTEM = """你是 PMO 的汇总器。给你一组已完成任务的结果，写一份简报：
- 先说整体是否达成目标
- 再列每个任务的产出与缺口
- 最后给出下一步建议（不超过 3 条）
中文，不要 Markdown 标题层级超过三级。"""


def llm_chat(base: str, key: str, model: str, messages: list[dict], timeout: float = 120.0,
             temperature: float = 0.2) -> str:
    url = base.rstrip("/") + "/chat/completions"
    payload = json.dumps({
        "model": model,
        "messages": messages,
        "temperature": temperature,
        "stream": False,
    }, ensure_ascii=False).encode("utf-8")
    request = urllib.request.Request(url, data=payload, method="POST", headers={
        "Content-Type": "application/json; charset=utf-8",
        "Authorization": "Bearer " + key,
    })
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            body = json.loads(response.read().decode("utf-8", "replace"))
    except urllib.error.HTTPError as error:
        detail = error.read().decode("utf-8", "replace")[:400]
        raise SystemExit(f"LLM 调用失败 {error.code}: {detail}") from None
    except urllib.error.URLError as error:
        raise SystemExit(f"LLM 连接失败：{error.reason}") from None
    choices = body.get("choices") or []
    if not choices:
        raise SystemExit("LLM 返回没有 choices：" + json.dumps(body, ensure_ascii=False)[:400])
    message = choices[0].get("message") or {}
    return str(message.get("content") or "")


def strip_fence(text: str) -> str:
    text = text.strip()
    if text.startswith("```"):
        lines = text.splitlines()
        if lines:
            lines = lines[1:]
        while lines and lines[-1].strip().startswith("```"):
            lines.pop()
        text = "\n".join(lines)
    return text.strip()


def plan_tasks(base: str, key: str, model: str, goal: str, accounts: list[dict]) -> list[dict]:
    account_line = ", ".join(f"{a['id']}({a['name']})" for a in accounts) or "无可用账号"
    reply = llm_chat(base, key, model, [
        {"role": "system", "content": PLAN_SYSTEM},
        {"role": "user", "content": f"可用执行账号：{account_line}\n\n目标：{goal}"},
    ])
    raw = strip_fence(reply)
    try:
        parsed = json.loads(raw)
    except json.JSONDecodeError:
        raise SystemExit("规划结果不是合法 JSON：\n" + raw[:800]) from None
    tasks = parsed.get("tasks") if isinstance(parsed, dict) else parsed
    if not isinstance(tasks, list) or not tasks:
        raise SystemExit("规划结果没有任务：" + raw[:400])

    cleaned = []
    seen = set()
    for index, item in enumerate(tasks):
        if not isinstance(item, dict):
            continue
        task_id = str(item.get("id") or f"t{index + 1}").strip()
        if task_id in seen:
            task_id = f"{task_id}-{index}"
        seen.add(task_id)
        intent = str(item.get("intent") or "").strip()
        if not intent:
            continue
        caps = item.get("capability") or ["chat.send", "chat.read"]
        caps = [str(c) for c in caps if str(c).strip()]
        needs = [str(n) for n in (item.get("needs") or [])]
        inputs = {str(k): str(v) for k, v in (item.get("inputs") or {}).items()}
        cleaned.append({"id": task_id, "intent": intent, "needs": needs,
                        "capability": caps, "inputs": inputs})
    if not cleaned:
        raise SystemExit("规划结果里没有可执行任务")
    return cleaned[:12]


def topo_order(tasks: list[dict]) -> list[dict]:
    by_id = {t["id"]: t for t in tasks}
    ordered: list[dict] = []
    pending = list(tasks)
    guard = 0
    while pending:
        guard += 1
        if guard > 1000:
            raise SystemExit("依赖成环，无法排序")
        progressed = False
        for task in list(pending):
            if all(need in {t["id"] for t in ordered} for need in task["needs"] if need in by_id):
                ordered.append(task)
                pending.remove(task)
                progressed = True
        if not progressed:
            raise SystemExit("依赖指向了不存在的任务：" + str([t["id"] for t in pending]))
    return ordered


def submit_plan(client: Client, ordered: list[dict], accounts: list[dict],
                run_id: str, ttl_seconds: int, budget_seconds: int) -> dict[str, str]:
    account_ids = [a["id"] for a in accounts if a.get("logged_in")]
    mapping: dict[str, str] = {}
    for index, task in enumerate(ordered):
        upstream = {}
        for need in task["needs"]:
            upstream_task_id = mapping.get(need)
            if not upstream_task_id:
                continue
            record = client.task(upstream_task_id)
            upstream[need] = (record.get("result") or record.get("error") or "")[:2000]
        inputs = dict(task["inputs"])
        if upstream:
            inputs["upstream"] = json.dumps(upstream, ensure_ascii=False)

        target = account_ids[index % len(account_ids)] if account_ids else None
        envelope = {
            "v": 1,
            "task_id": f"plan-{run_id}-{task['id']}",
            "parent": None,
            "from": "PMO",
            "to": f"acct-{target}" if target else None,
            "capability": task["capability"],
            "intent": task["intent"],
            "inputs": inputs,
            "budget": {"max_seconds": budget_seconds, "max_tokens": 60000, "max_calls": 40},
            "deadline": int((time.time() + ttl_seconds) * 1000),
            "idempotency_key": f"{run_id}-{task['id']}",
        }
        status, body = client.submit(envelope)
        if status >= 400:
            print(f"  ! {task['id']} 派单失败 {status}: {str(body)[:200]}")
            continue
        mapping[task["id"]] = body["task_id"]
        print(f"  + {task['id']} -> {body['task_id']} (acct={target})")
    return mapping


def wait_all(client: Client, mapping: dict[str, str], timeout: float, poll: float = 3.0) -> dict[str, dict]:
    terminal = {"done", "failed", "cancelled", "rejected"}
    deadline = time.time() + timeout
    results: dict[str, dict] = {}
    while time.time() < deadline:
        for plan_id, task_id in mapping.items():
            if plan_id in results:
                continue
            record = client.task(task_id)
            if record.get("state") in terminal:
                results[plan_id] = record
                print(f"  = {plan_id}: {record.get('state')} {(record.get('result') or record.get('error') or '')[:60]}")
        if len(results) == len(mapping):
            return results
        time.sleep(poll)
    for plan_id, task_id in mapping.items():
        if plan_id not in results:
            results[plan_id] = client.task(task_id)
    return results


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="PMO 规划器 + 派单 + 汇总")
    parser.add_argument("--goal", required=True, help="一句话目标")
    parser.add_argument("--base-url", default=os.environ.get("PMO_BASE_URL", "http://127.0.0.1:47615"))
    parser.add_argument("--token")
    parser.add_argument("--key-file")
    parser.add_argument("--orchestration-dir")
    parser.add_argument("--dry-run", action="store_true", help="只打印计划，不派单")
    parser.add_argument("--ttl-seconds", type=int, default=3600)
    parser.add_argument("--budget-seconds", type=int, default=900)
    parser.add_argument("--wait-seconds", type=float, default=1800)
    parser.add_argument("--no-report", action="store_true", help="不调用 LLM 汇总，直接打印原始结果")
    parser.add_argument("--out", help="把结果与报告写到这个文件")
    args = parser.parse_args(argv)

    llm_base = os.environ.get("PMO_LLM_BASE") or ""
    llm_key = os.environ.get("PMO_LLM_KEY") or ""
    llm_model = os.environ.get("PMO_LLM_MODEL") or ""
    if not (llm_base and llm_key and llm_model):
        raise SystemExit("先设置 PMO_LLM_BASE / PMO_LLM_KEY / PMO_LLM_MODEL")

    directory = orchestration_dir(args.orchestration_dir)
    token = args.token or os.environ.get("PMO_TOKEN") or read_text_file(directory / "pmo.token", "编排令牌")
    key_path = args.key_file or (directory / "pmo.key")
    import base64
    from pathlib import Path

    key = base64.b64decode(Path(key_path).read_text(encoding="ascii").strip()) if Path(key_path).exists() else None
    client = Client(args.base_url, token, key)

    accounts = client.accounts()
    print(f"可用账号 {len([a for a in accounts if a.get('logged_in')])}/{len(accounts)}")
    tasks = plan_tasks(llm_base, llm_key, llm_model, args.goal, accounts)
    ordered = topo_order(tasks)
    print(f"计划 {len(ordered)} 个任务：")
    for task in ordered:
        needs = (" needs=" + ",".join(task["needs"])) if task["needs"] else ""
        print(f"  - {task['id']}: {task['intent']}{needs}")
    if args.dry_run:
        print(json.dumps(ordered, ensure_ascii=False, indent=2))
        return 0

    run_id = uuid.uuid4().hex[:8]
    print(f"\n派单 run={run_id}")
    mapping = submit_plan(client, ordered, accounts, run_id, args.ttl_seconds, args.budget_seconds)
    if not mapping:
        raise SystemExit("没有任何任务派单成功")

    print("\n等待执行…")
    results = wait_all(client, mapping, args.wait_seconds)

    payload = {"goal": args.goal, "plan": ordered,
               "tasks": {pid: {k: rec.get(k) for k in ("task_id", "state", "account", "result", "error", "blocked")}
                         for pid, rec in results.items()}}
    report = ""
    if not args.no_report:
        digest = json.dumps(payload, ensure_ascii=False)[:24000]
        report = llm_chat(llm_base, llm_key, llm_model, [
            {"role": "system", "content": REPORT_SYSTEM},
            {"role": "user", "content": digest},
        ], temperature=0.3)
        print("\n===== 简报 =====\n" + report)

    if args.out:
        with open(args.out, "w", encoding="utf-8") as handle:
            json.dump(payload, handle, ensure_ascii=False, indent=2)
            if report:
                handle.write("\n\n" + report)
        print("\n已写入 " + args.out)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())