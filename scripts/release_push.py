#!/usr/bin/env python3
"""跨平台发版：push 源码 → 等 GitHub Actions 打包 → 校验 Release 资产。

与 release-push.ps1 等价，给 Linux/macOS 或 CI 用。

    python3 scripts/release_push.py                  # 用本机 git 凭据推送，匿名轮询（public 仓库）
    GITHUB_TOKEN=ghp_xxx python3 scripts/release_push.py --timeout 25

Token 权限（二选一）：
    classic PAT      : repo + workflow
    fine-grained PAT : Contents=Read and write, Workflows=Read and write, Actions=Read
Workflows 权限是必须的：本次提交包含 .github/workflows/windows.yml 的修改。

脚本不写 git config / remote；push 只用一次性 URL，退出即失效。
"""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path

API = "https://api.github.com"


def run_git(args: list[str], cwd: Path) -> subprocess.CompletedProcess:
    return subprocess.run(["git", *args], cwd=cwd, capture_output=True, text=True)


def read_version(root: Path) -> str:
    csproj = (root / "src" / "MuseLauncher" / "MuseLauncher.csproj").read_text(encoding="utf-8")
    match = re.search(r"<InformationalVersion>([^<]+)</InformationalVersion>", csproj)
    if not match:
        raise SystemExit("csproj 缺少 InformationalVersion")
    return match.group(1).strip()


def api_get(path: str, token: str) -> dict:
    headers = {
        "Accept": "application/vnd.github+json",
        "User-Agent": "muse-release-push",
    }
    if token:
        headers["Authorization"] = "Bearer " + token
    request = urllib.request.Request(API + path, headers=headers)
    with urllib.request.urlopen(request, timeout=20) as response:
        return json.loads(response.read().decode("utf-8", "replace"))


def api_try(path: str, token: str) -> dict | None:
    try:
        return api_get(path, token)
    except urllib.error.HTTPError as error:
        if error.code == 404:
            return None
        raise
    except urllib.error.URLError:
        return None


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="推送并发版")
    parser.add_argument("--token", default=os.environ.get("GITHUB_TOKEN", ""))
    parser.add_argument("--owner", default="wdw6733")
    parser.add_argument("--repo", default="muse-launcher-windows")
    parser.add_argument("--branch", default="main")
    parser.add_argument("--timeout", type=int, default=25, help="等待构建的分钟数")
    parser.add_argument("--no-push", action="store_true", help="只轮询，不推送")
    args = parser.parse_args(argv)

    root = Path(__file__).resolve().parent.parent
    version = read_version(root)
    tag = "v" + version
    print(f"目标版本：{tag}")

    if not args.no_push:
        status = run_git(["status", "--porcelain"], root).stdout.strip()
        if status:
            raise SystemExit("工作区有未提交改动，先提交：\n" + status)
        head = run_git(["rev-parse", "HEAD"], root).stdout.strip()
        print(f"推送 {head[:7]} → {args.branch}")
        if args.token:
            target = f"https://x-access-token:{args.token}@github.com/{args.owner}/{args.repo}.git"
        else:
            target = "origin"
        pushed = run_git(["push", target, f"HEAD:refs/heads/{args.branch}"], root)
        if pushed.returncode != 0:
            sys.stderr.write(pushed.stderr)
            raise SystemExit("push 失败（检查 token 是否有 Workflows: write）")
        print("推送完成")
    else:
        head = run_git(["rev-parse", "HEAD"], root).stdout.strip()

    deadline = time.time() + args.timeout * 60
    run_id = None
    while time.time() < deadline:
        runs = api_try(f"/repos/{args.owner}/{args.repo}/actions/runs?per_page=5&branch={args.branch}", args.token)
        if not runs or not runs.get("workflow_runs"):
            time.sleep(8)
            continue
        run = runs["workflow_runs"][0]
        if not args.no_push and run.get("head_sha") != head:
            time.sleep(8)
            continue
        run_id = run.get("id")
        print(f"Actions #{run.get('run_number')} {run.get('status')}/{run.get('conclusion')}")
        if run.get("status") == "completed":
            if run.get("conclusion") != "success":
                print("构建失败：" + str(run.get("html_url")))
                return 1
            break
        time.sleep(10)

    print("构建成功，等待 Release 资产…")
    for _ in range(30):
        release = api_try(f"/repos/{args.owner}/{args.repo}/releases/tags/{tag}", args.token)
        if release and release.get("assets"):
            print()
            print(f"Release {tag} 已发布：")
            for asset in release["assets"]:
                print(f"  {asset['name']:<52} {asset['size'] / 1024 / 1024:8.1f} MB")
            print()
            print(f"客户端点「检查更新」即可看到 {version}。发布页：{release.get('html_url')}")
            return 0
        time.sleep(6)

    print("构建完成但没查到 Release 资产，去 Releases 页面确认。")
    if run_id:
        print(f"  https://github.com/{args.owner}/{args.repo}/actions/runs/{run_id}")
    return 2


if __name__ == "__main__":
    raise SystemExit(main())