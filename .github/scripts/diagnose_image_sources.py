#!/usr/bin/env python3
"""Compare public image-source reachability from GitHub-hosted runner platforms."""
from __future__ import annotations
import json
import socket
import ssl
import time
from pathlib import Path
from urllib.parse import urlparse
import requests

TARGETS = {
    "openverse": "https://api.openverse.org/v1/images/?q=university+campus&license=cc0%2Cby%2Cby-sa%2Cpdm&page_size=1",
    "wikimedia-commons": "https://commons.wikimedia.org/w/api.php?action=query&format=json&list=search&srsearch=university%20campus&srnamespace=6&srlimit=1",
    "internet-archive": "https://archive.org/advancedsearch.php?q=mediatype%3Aimage%20AND%20campus&fl%5B%5D=identifier&rows=1&page=1&output=json",
    "loc": "https://www.loc.gov/photos/?q=university%20campus&fo=json&c=1",
    "digital-commonwealth": "https://www.digitalcommonwealth.org/search.json?q=university%20campus",
    "tsinghua": "https://www.tsinghua.edu.cn/",
    "bit": "https://www.bit.edu.cn/",
    "zju": "https://www.zju.edu.cn/",
    "whu": "https://www.whu.edu.cn/",
    "scu": "https://www.scu.edu.cn/",
}
HEADERS = {"User-Agent": "ClassIsland-UniversityWallpaper/1.0 (+https://github.com/Vertors-awa/ClassIsland-UniversityWallpaper-/; network diagnostic)"}


def probe(name: str, url: str) -> dict:
    host = urlparse(url).hostname
    result = {"source": name, "host": host, "url": url}
    try:
        started = time.perf_counter()
        addresses = socket.getaddrinfo(host, 443, type=socket.SOCK_STREAM)
        result["dns_ms"] = round((time.perf_counter() - started) * 1000, 1)
        result["resolved_ips"] = sorted({entry[4][0] for entry in addresses})
    except Exception as exc:
        result.update(status="dns_error", error=f"{type(exc).__name__}: {exc}")
        return result
    try:
        started = time.perf_counter()
        with socket.create_connection((host, 443), timeout=8) as raw:
            with ssl.create_default_context().wrap_socket(raw, server_hostname=host):
                result["tls_ms"] = round((time.perf_counter() - started) * 1000, 1)
    except Exception as exc:
        result.update(status="tls_error", error=f"{type(exc).__name__}: {exc}")
        return result
    try:
        started = time.perf_counter()
        with requests.Session() as session:
            session.trust_env = False
            response = session.get(url, headers=HEADERS, timeout=(8, 15), allow_redirects=True, stream=True)
            result.update(
                status="http",
                http_status=response.status_code,
                elapsed_ms=round((time.perf_counter() - started) * 1000, 1),
                final_host=urlparse(response.url).hostname,
                content_type=response.headers.get("Content-Type", ""),
                server=response.headers.get("Server", ""),
                retry_after=response.headers.get("Retry-After", ""),
                request_id=response.headers.get("X-Request-ID") or response.headers.get("X-Request-Id", ""),
            )
            response.close()
    except Exception as exc:
        result.update(status="http_error", error=f"{type(exc).__name__}: {exc}")
    return result


def main():
    rows = [probe(name, url) for name, url in TARGETS.items()]
    Path("network-diagnostics.json").write_text(json.dumps({
        "runner_os": __import__("platform").platform(),
        "python": __import__("sys").version,
        "trust_env": False,
        "results": rows,
    }, ensure_ascii=False, indent=2), encoding="utf-8")
    for row in rows:
        print(json.dumps(row, ensure_ascii=False))
    print("Wrote network-diagnostics.json")


if __name__ == "__main__":
    main()
