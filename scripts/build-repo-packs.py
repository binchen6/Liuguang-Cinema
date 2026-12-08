#!/usr/bin/env python3
"""可复现构建七仓官方桌面适配包（1.0.2+）与 manifest.json（仅标准库，零凭据分发）。

用法：
  py scripts/build-repo-packs.py \
      --references "C:/path/to/reference-repos" \
      --inventory  "path/to/repository-inventory.json" \
      --output-root "artifacts/release-2.2.2-beta3/repopacks-1.0.2" \
      --version 1.0.2 \
      --release-tag reference-repositories-v1.0.2 \
      --sync-assets src/TV/Assets/RepoPacks
"""

from __future__ import annotations

import argparse
import collections
import copy
import datetime
import hashlib
import json
import pathlib
import shutil
import zipfile
from urllib.parse import urlsplit

ALIASES = {
    "csp_DoubanCAT": "csp_Douban",
    "csp_BiliCAT": "csp_Bili",
    "csp_HBBiliYSCAT": "csp_Bili",
    "csp_MoggCAT": "csp_Mogg",
    "csp_WoggCAT": "csp_Wogg",
    "csp_HBAppQiCAT": "csp_AppQi",
    "csp_HBgetappCAT": "csp_AppGet",
    "csp_ChangZhangCAT": "csp_Czsapp",
    "csp_Xb6vCAT": "csp_Xb6v",
    "csp_KanqiuCAT": "csp_Kanqiu",
    "csp_PushCAT": "csp_Push",
    "csp_HB360CAT": "csp_Kan360",
    "csp_BiliAmns": "csp_Bili",
    "csp_DoubanAmns": "csp_Douban",
    "csp_WoggAmns": "csp_Wogg",
}

REPOS = {
    "肥猫": {
        "pack_id": "feimao-desktop",
        "name": "肥猫仓库适配包",
        "origin": "http://肥猫.net/",
        "extra_hosts": ["肥猫.net"],
        "extra_urls": [],
        "disable_host_match": False,
    },
    "摸鱼": {
        "pack_id": "moyu-desktop",
        "name": "摸鱼仓库适配包",
        "origin": "http://www.y456y.com/",
        "extra_hosts": ["www.y456y.com"],
        "extra_urls": [],
        "disable_host_match": False,
    },
    "潇洒": {
        "pack_id": "xiaosa-desktop",
        "name": "潇洒仓库适配包",
        "origin": "https://9877.kstore.space/sun.json",
        "extra_hosts": [],
        "extra_urls": [],
        "disable_host_match": True,
    },
    "小虎斑": {
        "pack_id": "xiaohuban-desktop",
        "name": "小虎斑仓库适配包",
        "origin": "http://hb.小虎斑.site:25252/仅供测试/",
        "extra_hosts": ["hb.小虎斑.site"],
        "extra_urls": [],
        "disable_host_match": False,
    },
    "饭太硬": {
        "pack_id": "fantaitang",
        "name": "饭太硬桌面适配包",
        "origin": "http://www.饭太硬.cc/tv",
        "extra_hosts": ["饭太硬.cc", "饭太硬.net", "fty.888484.xyz", "www.饭太硬.cc", "www.饭太硬.net"],
        "extra_urls": ["http://www.饭太硬.net/tv"],
        "disable_host_match": False,
    },
    "嗷呜": {
        "pack_id": "aowu-desktop",
        "name": "嗷呜仓库适配包",
        "origin": "http://itv666.cc/aowu/config.webp",
        "extra_hosts": ["itv666.cc"],
        "extra_urls": [],
        "disable_host_match": False,
    },
    "王二小": {
        "pack_id": "wangerxiao-desktop",
        "name": "王二小仓库适配包",
        "origin": "http://new.王二小放牛娃.top",
        "extra_hosts": ["new.王二小放牛娃.top"],
        "extra_urls": [],
        "disable_host_match": False,
    },
}


def dump_json(path: pathlib.Path, value: object) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def compute_site_identity(site: dict) -> str:
    value = [
        str(site.get("api", "")).strip().lower(),
        int(site.get("type", 3)),
        site.get("ext"),
        site.get("header"),
    ]
    canonical = json.dumps(value, ensure_ascii=False, sort_keys=True, separators=(",", ":"))
    return hashlib.sha256(canonical.encode("utf-8")).hexdigest()


def compute_repository_signature(sites: list[dict]) -> list[str]:
    result = set()
    for site in sites:
        key = str(site.get("key", "")).strip().lower()
        api = str(site.get("api", "")).strip()
        api_token = api.lower() if api.startswith("csp_") else "script-or-http"
        result.add(f"{key}\t{api_token}")
    return sorted(result)


def compute_repository_fingerprint(sites: list[dict]) -> str:
    canonical = "\n".join(compute_repository_signature(sites))
    return hashlib.sha256(canonical.encode("utf-8")).hexdigest()


def load_legacy_moyu(seed_zip: pathlib.Path | None) -> tuple[list[dict], dict[str, bytes]]:
    if seed_zip is None or not seed_zip.is_file():
        return [], {}
    rules: list[dict] = []
    assets: dict[str, bytes] = {}
    with zipfile.ZipFile(seed_zip) as archive:
        pack_json = json.loads(archive.read("pack.json").decode("utf-8-sig"))
        for rule in pack_json.get("sites") or []:
            if str(rule.get("kind") or "").lower() != "info":
                rules.append(rule)
                if str(rule.get("kind") or "").lower() == "js":
                    script = str(rule.get("scriptFile") or "")
                    if script and script in archive.namelist():
                        assets[script] = archive.read(script)
    return rules, assets


def build_zip(directory: pathlib.Path, dist: pathlib.Path, version: str) -> pathlib.Path:
    target = dist / f"{directory.name}-v{version}.zip"
    with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
        for file in sorted(directory.rglob("*")):
            if not file.is_file():
                continue
            info = zipfile.ZipInfo(file.relative_to(directory).as_posix(), (2026, 12, 6, 0, 0, 0))
            info.compress_type = zipfile.ZIP_DEFLATED
            info.external_attr = 0o100644 << 16
            archive.writestr(info, file.read_bytes())
    return target


def read_reference_config(repo_dir: pathlib.Path) -> dict:
    with zipfile.ZipFile(repo_dir / "本地包.zip") as archive:
        return json.loads(archive.read("config.json").decode("utf-8-sig"))


def read_reference_addresses(repo_dir: pathlib.Path) -> list[str]:
    urls: list[str] = []
    for filename in ("地址.txt", "接口地址.txt"):
        address_file = repo_dir / filename
        if not address_file.is_file():
            continue
        for raw_line in address_file.read_text(encoding="utf-8-sig").splitlines():
            line = raw_line.strip()
            if not line or line.startswith("#"):
                continue
            parsed = urlsplit(line)
            if parsed.scheme in ("http", "https") and parsed.hostname:
                urls.append(line)
    return urls


def main() -> int:
    parser = argparse.ArgumentParser(description="构建七仓官方桌面适配包与清单")
    parser.add_argument("--references", type=pathlib.Path, required=True, help="参考七仓目录（含 肥猫/摸鱼/潇洒/小虎斑/饭太硬/嗷呜/王二小）")
    parser.add_argument("--inventory", type=pathlib.Path, required=True, help="由 repository-adaptation-regressions 产出的 repository-inventory.json")
    parser.add_argument("--version", default="1.0.2", help="适配包语义化版本（默认 1.0.2）")
    parser.add_argument("--release-tag", default="reference-repositories-v1.0.2", help="GitHub Release 标签名")
    parser.add_argument("--output-root", type=pathlib.Path, required=True, help="输出目录（生成 packs/、dist/、manifest.json、docs/）")
    parser.add_argument("--seed-moyu-zip", type=pathlib.Path, default=None, help="既有摸鱼适配包 ZIP（用于保留经验证的 JS 规则脚本）")
    parser.add_argument("--sync-assets", type=pathlib.Path, default=None, help="同步产出 ZIP 与 manifest.json 到指定 Assets/RepoPacks 目录")
    args = parser.parse_args()

    repo_root = pathlib.Path(__file__).resolve().parent.parent
    output = args.output_root.resolve()
    output.mkdir(parents=True, exist_ok=True)
    dist = output / "dist"
    dist.mkdir(parents=True, exist_ok=True)

    seed_zip = args.seed_moyu_zip
    if seed_zip is None:
        candidates = sorted((repo_root / "src/TV/Assets/RepoPacks").glob("moyu-desktop-v*.zip"))
        if candidates:
            seed_zip = candidates[-1]
    legacy_moyu_rules, legacy_moyu_assets = load_legacy_moyu(seed_zip)

    inventory = json.loads(args.inventory.read_text(encoding="utf-8-sig"))
    lookup = {(site["repository"], site["Key"]): site for site in inventory}

    entries: list[dict] = []
    coverage: list[dict] = []
    counts: collections.Counter[str] = collections.Counter()

    for label, meta in REPOS.items():
        repo_dir = args.references / label
        config = read_reference_config(repo_dir)
        pack_id = meta["pack_id"]
        origin = meta["origin"]

        origins = list(dict.fromkeys([origin] + meta["extra_urls"] + read_reference_addresses(repo_dir)))
        sites = config.get("sites") or []
        first_key = sites[0]["key"]
        fingerprint = lookup[(label, first_key)]["fingerprint"]
        signature = compute_repository_signature(sites)

        rules: list[dict] = []
        extensions: list[dict] = []
        assets: dict[str, bytes] = {}

        for site in sites:
            inv = lookup[(label, site["key"])]
            api = str(site.get("api") or "")
            match: dict = {"key": site["key"]}
            if api.startswith("csp_"):
                match["api"] = api
            fallback: dict = {
                **match,
                "kind": "info",
                "title": site["name"],
                "message": "新版适配需升级客户端；旧客户端继续沿用自身已有实现。",
            }
            old = next(
                (
                    r
                    for r in legacy_moyu_rules
                    if label == "摸鱼"
                    and str(r.get("api") or "").lower() == api.lower()
                    and (not r.get("key") or r["key"] == site["key"])
                ),
                None,
            )
            extension: dict | None = None
            status = "restricted"
            reason = "尚无经验证的桌面协议或可移植实现；仅提供状态说明，未确认播放。"
            if old:
                fallback = {**copy.deepcopy(old), **match}
                status = "legacy-rule"
                reason = "保留既有摸鱼站点规则；本次未重新确认在线播放。"
                if str(fallback.get("kind") or "").lower() == "js":
                    script = str(fallback.get("scriptFile") or "")
                    if script in legacy_moyu_assets:
                        assets[script] = legacy_moyu_assets[script]
            if inv.get("native"):
                status = "native"
                reason = f"客户端现有路由：{inv['native']}；接口状态另见实测记录。"
            elif inv.get("js") or inv.get("python"):
                status = "script"
                reason = "使用原仓库脚本及客户端通用运行时；不重新分发 JAR 或账号参数。"
            elif api in ALIASES:
                status = "alias"
                reason = f"仓库类名映射到 {ALIASES[api]}；保留当前仓库 ext 与会话，尚需逐站实播。"
                extension = {
                    **match,
                    "kind": "alias",
                    "aliasApi": ALIASES[api],
                    "requires": ["pack-extensions-v1"],
                }
                if ALIASES[api] in ("csp_AppQi", "csp_AppGet"):
                    extension["requires"].append("android-app-v1")
                    extension["overrideUniversal"] = True
                    extension["verification"] = "protocol"
            elif inv.get("genericHtml"):
                status = "generic-discovery"
                reason = "交由客户端通用 CMS/HTML 发现；未逐站确认首页和播放。"

            if fallback["kind"] == "info":
                fallback["message"] = reason
            if extension is None and fallback["kind"] != "info":
                extension = copy.deepcopy(fallback)
                extension["requires"] = ["pack-extensions-v1"]
            if extension is not None:
                extension["requires"].append("rule-reuse-v1")
                extension["reuseIdentities"] = [compute_site_identity(site)]
                extension["features"] = ["home", "category", "search", "detail", "play"]
                extensions.append(extension)

            rules.append(fallback)
            coverage.append(
                {
                    "repository": label,
                    "key": site["key"],
                    "name": site["name"],
                    "api": api if api.startswith("csp_") else "script-or-http",
                    "status": status,
                    "pack": pack_id,
                    "reason": reason,
                }
            )
            counts[status] += 1

        hosts = (
            []
            if meta["disable_host_match"]
            else list(dict.fromkeys(meta["extra_hosts"] + [urlsplit(u).hostname for u in origins if urlsplit(u).hostname]))
        )
        definition: dict = {
            "id": pack_id,
            "name": meta["name"],
            "version": args.version,
            "description": "按仓库独立导入；按仓库身份兼容备用网址，重复规则比较并复用。包含受限说明，不代表全站可播放。",
            "restrictToRepository": True,
            "matchHosts": hosts,
            "matchRepositoryUrls": origins,
            "repositoryFingerprints": [fingerprint],
            "repositorySignature": signature,
            "sites": rules,
        }
        if extensions:
            definition["extensions"] = {"schemaVersion": 1, "sites": extensions}

        folder = output / "packs" / pack_id
        if folder.exists():
            shutil.rmtree(folder)
        folder.mkdir(parents=True, exist_ok=True)
        dump_json(folder / "pack.json", definition)
        (folder / "README.md").write_text(
            f"# {definition['name']}\n\n"
            f"{definition['description']}\n\n"
            f"参考入口：{origin}\n\n"
            f"共 {len(rules)} 项站点规则/说明；无须下载逐站包。仓库指纹与站点签名识别备用域名。"
            f"复用须明确声明 `rule-reuse-v1` 且 API、类型、ext、header 的规范化摘要一致，避免混用不同站点协议参数。"
            f"验证等级、功能覆盖及优先级决定相同站点的更优规则；说明卡不会覆盖可用实现。\n\n"
            f"HBAppQi/HBgetapp 的 `overrideUniversal` 用于避免未识别的安卓类名被通用 HTML 接管；它们实际使用表单与 AES JSON 协议。\n\n"
            f"旧客户端只读取 `sites`，忽略 `extensions`。公开 ZIP 不包含原 JAR、SO、ext 账号和私人密钥。\n",
            encoding="utf-8",
        )
        for rel_name, data in assets.items():
            target_asset = folder / rel_name
            target_asset.parent.mkdir(parents=True, exist_ok=True)
            target_asset.write_bytes(data)

        archive = build_zip(folder, dist, args.version)
        entries.append(
            {
                "id": pack_id,
                "name": definition["name"],
                "version": args.version,
                "description": definition["description"],
                "matchHosts": definition["matchHosts"],
                "repositoryFingerprints": definition["repositoryFingerprints"],
                "repositorySignature": signature,
                "matchRepositoryUrls": origins,
                "downloadUrl": f"https://github.com/binchen6/Liuguang-RepoPacks/releases/download/{args.release_tag}/{archive.name}",
                "sha256": hashlib.sha256(archive.read_bytes()).hexdigest(),
                "sizeBytes": archive.stat().st_size,
                "siteCount": len(rules),
            }
        )

    manifest = {
        "schemaVersion": 1,
        "updatedAt": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "packs": entries,
        "aliases": {"y456y": "moyu-desktop"},
    }
    dump_json(output / "manifest.json", manifest)
    dump_json(output / "docs" / "reference-site-coverage.json", coverage)

    if args.sync_assets is not None:
        sync_dir = args.sync_assets.resolve()
        sync_dir.mkdir(parents=True, exist_ok=True)
        for old_zip in sync_dir.glob("*.zip"):
            old_zip.unlink()
        for built_zip in sorted(dist.glob(f"*-v{args.version}.zip")):
            shutil.copy2(built_zip, sync_dir / built_zip.name)
        shutil.copy2(output / "manifest.json", sync_dir / "manifest.json")

    print(
        json.dumps(
            {
                "version": args.version,
                "sites": len(coverage),
                "generatedPacks": len(entries),
                "status": dict(counts),
                "syncedAssets": str(args.sync_assets) if args.sync_assets else None,
            },
            ensure_ascii=False,
        )
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
