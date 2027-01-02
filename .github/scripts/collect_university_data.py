#!/usr/bin/env python3
"""Collect public university photo metadata and separately licensed campus photos."""
from __future__ import annotations
import argparse, hashlib, ipaddress, json, os, re, socket, time, shutil, subprocess, threading
from concurrent.futures import ThreadPoolExecutor, as_completed
from pathlib import Path
from urllib.parse import quote, urljoin, urlparse
from email.utils import parsedate_to_datetime
from datetime import datetime, timezone
import requests
from bs4 import BeautifulSoup
from PIL import Image
from io import BytesIO

# Optional zero-shot visual audit. It runs only in the collection workflow and is
# deliberately not bundled into the ClassIsland plugin.
VISION_MODEL_ID = "MobileCLIP2-S0 (OpenCLIP; dfndr2b)"
VISION_MODEL_ENABLED = os.environ.get("CAMPUS_VISION_MODEL", "0") == "1"
VISION_MODEL_LOCK = threading.Lock()
VISION_MODEL_STATE = {"model": None, "preprocess": None, "tokenizer": None, "text_features": None, "error": None}
VISION_AUDIT_LOCK = threading.Lock()
VISION_AUDIT_COUNTS = {"pass": 0, "reject": 0, "review": 0, "error": 0}
VISION_AUDIT_RECORDS = []
VISION_SWEEP_ENABLED = os.environ.get("CAMPUS_VISION_SWEEP", "0") == "1"
VISION_SWEEP_FLOORS = (0.18, 0.22, 0.26, 0.30)
VISION_SWEEP_COUNTS = {
    f"{floor:.8f}": {"pass": 0, "reject": 0, "review": 0}
    for floor in VISION_SWEEP_FLOORS
}
VISION_AUDIT_SECONDS = 0.0
# Use broader, visually grounded descriptions so ordinary campus architecture and
# outdoor scenery are recognized even when the image contains no readable university
# name. Keep explicit exclusion classes for posters, portraits and non-photo graphics.
VISION_PROMPT_VERSION = "campus-v4-mobileclip2"
VISION_AUDIT_PROFILE = os.environ.get("CAMPUS_VISION_PROFILE", "strict").strip().lower()
if VISION_AUDIT_PROFILE not in {"strict", "relaxed"}:
    raise ValueError(f"unsupported CAMPUS_VISION_PROFILE: {VISION_AUDIT_PROFILE}")
VISION_LABELS = [
    "A real outdoor photograph of a school or university campus: academic buildings, lecture halls, teaching buildings, libraries, dormitories, campus roads, plazas, lawns or the grounds around the buildings.",
    "A close-up photo mainly showing a school name, university sign, gate lettering, building nameplate, logo board or other readable campus signage.",
    "A designed promotional image rather than a documentary photo: an advertisement, admissions or recruitment poster, event notice, flyer, banner, brochure cover or text-heavy publicity graphic.",
    "A photo whose main subject is people: an individual portrait, face, group photo, crowd, graduation group, ceremony or campus event participants.",
    "An indoor-only scene: classroom interior, lecture room, office, laboratory, library reading room, hallway, corridor or indoor facilities.",
    "A real outdoor campus environment or campus scenery: trees, gardens, lawns, lakes, ponds, courtyards, walkways, squares, sports grounds or a green space with campus buildings in the background.",
    "An outdoor landscape, street or building with no clear school or university context, such as an ordinary city street, commercial complex, residential building, factory, mountain or tourist attraction.",
    "Non-photographic or composited content: screenshot, map, diagram, collage, montage, logo, emblem, QR code, illustration, rendering or graphic design.",
]

def classify_vision_scores(scores, campus_floor=None):
    """Classify normalized MobileCLIP2 zero-shot probabilities."""
    if len(scores) != len(VISION_LABELS):
        return "review", "invalid-model-output"
    values = [float(value) for value in scores]
    if any(not (0.0 <= value <= 1.0) for value in values):
        return "review", "invalid-model-output"
    total = sum(values)
    if not (0.98 <= total <= 1.02):
        return "review", "invalid-model-output"
    campus = max(values[0], values[5])
    negative = {
        "signage": values[1], "poster_or_banner": values[2],
        "people_or_portrait": values[3], "indoor_scene": values[4],
        "unrelated_scene": values[6], "graphic_or_collage": values[7],
    }
    strongest_name, strongest = max(negative.items(), key=lambda item: item[1])
    if strongest_name == "graphic_or_collage" and strongest >= max(0.18, campus * 0.85):
        return "reject", strongest_name
    if strongest >= max(0.22, campus * 1.15):
        return "reject", strongest_name
    default_floor = 0.22 if VISION_AUDIT_PROFILE == "relaxed" else 0.30
    required_floor = default_floor if campus_floor is None else float(campus_floor)
    if campus >= required_floor and campus > strongest:
        return "pass", "campus-scene-mobileclip2"
    return "review", "ambiguous-visual-content"

def evaluate_vision_thresholds(scores):
    """Evaluate the same MobileCLIP2 probabilities at sample-only campus floors."""
    results = []
    for floor in VISION_SWEEP_FLOORS:
        verdict, reason = classify_vision_scores(scores, campus_floor=floor)
        results.append({
            "campusFloor": floor,
            "verdict": verdict,
            "reason": reason,
        })
    return results


def load_vision_model():
    if VISION_MODEL_STATE["model"] is not None:
        return VISION_MODEL_STATE
    if VISION_MODEL_STATE["error"]:
        raise RuntimeError(VISION_MODEL_STATE["error"])
    with VISION_MODEL_LOCK:
        if VISION_MODEL_STATE["model"] is not None:
            return VISION_MODEL_STATE
        try:
            import torch
            import open_clip
            torch.set_num_threads(min(4, os.cpu_count() or 1))
            model, _, preprocess = open_clip.create_model_and_transforms(
                "MobileCLIP2-S0", pretrained="dfndr2b",
                image_mean=(0, 0, 0), image_std=(1, 1, 1),
            )
            tokenizer = open_clip.get_tokenizer("MobileCLIP2-S0")
            model.eval()
            with torch.inference_mode():
                text_features = model.encode_text(tokenizer(VISION_LABELS))
                text_features = text_features / text_features.norm(dim=-1, keepdim=True)
            VISION_MODEL_STATE.update({
                "model": model, "preprocess": preprocess,
                "tokenizer": tokenizer, "text_features": text_features,
            })
            return VISION_MODEL_STATE
        except Exception as exc:
            VISION_MODEL_STATE["error"] = f"visual model unavailable: {type(exc).__name__}: {exc}"
            raise RuntimeError(VISION_MODEL_STATE["error"]) from exc


def inspect_with_vision_model(image):
    if not VISION_MODEL_ENABLED:
        return "pass", "model-disabled", []
    import torch
    state = load_vision_model()
    with VISION_MODEL_LOCK, torch.inference_mode():
        pixels = state["preprocess"](image.convert("RGB")).unsqueeze(0)
        image_features = state["model"].encode_image(pixels)
        image_features = image_features / image_features.norm(dim=-1, keepdim=True)
        logits = 100.0 * image_features @ state["text_features"].T
        scores = torch.softmax(logits, dim=-1)[0].cpu().tolist()
    verdict, reason = classify_vision_scores(scores)
    with VISION_AUDIT_LOCK:
        VISION_AUDIT_COUNTS[verdict] = VISION_AUDIT_COUNTS.get(verdict, 0) + 1
    return verdict, reason, [round(float(value), 8) for value in scores]



ROOT = Path(__file__).resolve().parents[2]
DATA = ROOT / "wallpaper-data"
BLOCK = re.compile(r"二维码|qr(?:[-_ ]?code)?|校徽|校标|logo|emblem|crest|截图|screenshot|拼图|collage|montage", re.I)
NON_PHOTO = re.compile(r"地图|平面图|示意图|路线图|校区图|校园图|信息图|插画|效果图|渲染图|map|diagram|infographic|illustration|rendering|floor[-_ ]?plan|site[-_ ]?plan|campus[-_ ]?map", re.I)
PROMO = re.compile(r"poster|海报|招生宣传|宣传册|宣传图|banner|广告|招生简章|宣传片|promotion|promotional|admission", re.I)
PERSON_OR_EVENT = re.compile(r"人像|肖像|合影|集体照|毕业照|军训|活动现场|活动照|人群|人物|crowd|portrait|group[-_ ]?photo|graduation|event|people|ceremony", re.I)
WIKI_INSTITUTION = re.compile(r"大学|学院|高校|学校|university|college|institute", re.I)
WIKI_UNRELATED = re.compile(r"校友|人物|校区列表|院系列表|出版社|出版集团|附属医院|医院|alumni|notable people|university press", re.I)
CAMPUS_SCENE = re.compile(r"校园|校区|校园风光|校园景观|教学楼|操场|宿舍|校门|校园建筑|校园湖|校园图书馆|林荫道|campus", re.I)
CAMPUS = re.compile(r"校园|校区|校园风光|校园景观|教学楼|图书馆|操场|宿舍|校门|景观|风景|建筑|广场|庭院|湖|林荫道|campus|university|college|building|library|landscape|scenic|architecture|gate|courtyard|garden|quad", re.I)
LICENSES = {"CC0", "CC0 1.0", "CC BY 4.0", "CC BY 3.0", "CC BY 2.0", "CC BY-SA 4.0", "CC BY-SA 3.0", "CC BY-SA 2.0", "Public domain"}
HEADERS = {"User-Agent": "ClassIsland-UniversityWallpaper/1.0 (+https://github.com/Vertors-awa/ClassIsland-UniversityWallpaper-/; public metadata collection)"}
# Network I/O is globally bounded; CPU-heavy OCR/QR inspection is separately throttled.
NETWORK_WORKERS = 16
CPU_WORKERS = min(2, os.cpu_count() or 2)
MAX_IMAGE_DOWNLOADS_PER_SCHOOL = 30
TEST_MAX_IMAGE_DOWNLOADS_PER_SCHOOL = 12
NETWORK_POOL = None
NETWORK_SLOTS = threading.BoundedSemaphore(NETWORK_WORKERS)
NETWORK_REQUEST_SLOTS = threading.BoundedSemaphore(8)
HOST_RATE_LOCK = threading.Lock()
HOST_LOCKS = {}
HOST_LAST_REQUEST = {}
# Conservative global pacing across concurrent schools, especially for Wikimedia.
HOST_MIN_INTERVAL = 2.0
HOST_MIN_INTERVALS = {
    "commons.wikimedia.org": 5.0,
    "api.openverse.org": 5.0,
}
HOST_COOLDOWN_UNTIL = {}
REQUEST_CONNECT_TIMEOUT = 10
REQUEST_READ_TIMEOUT = 25
REQUEST_RETRIES = 3
COLLECTION_TEST_MODE = False
TEST_RETRY_AFTER_CAP_SECONDS = 3.0
TEST_CONNECT_TIMEOUT = 5
TEST_READ_TIMEOUT = 10
TEST_REQUEST_RETRIES = 2
CPU_PROCESSING = threading.Semaphore(CPU_WORKERS)

def submit_network(fn, *args):
    NETWORK_SLOTS.acquire()
    try:
        future = NETWORK_POOL.submit(fn, *args)
    except Exception:
        NETWORK_SLOTS.release()
        raise
    future.add_done_callback(lambda _: NETWORK_SLOTS.release())
    return future

def validate_public_url(url):
    parsed=urlparse(url)
    if parsed.scheme!="https" or not parsed.hostname:
        raise ValueError("only HTTPS sources are allowed")
    host=parsed.hostname
    try:
        literal=ipaddress.ip_address(host)
        addresses=[literal]
    except ValueError:
        # Run DNS resolution in a killable process because getaddrinfo has no portable timeout.
        try:
            resolved=subprocess.run(["getent","ahosts",host],capture_output=True,text=True,timeout=3,check=True)
        except subprocess.TimeoutExpired as exc:
            raise TimeoutError(f"DNS lookup timed out after 3s: {host}") from exc
        except (subprocess.CalledProcessError, FileNotFoundError) as exc:
            raise OSError(f"DNS lookup failed: {host}: {exc}") from exc
        addresses=[]
        for line in resolved.stdout.splitlines():
            fields=line.split()
            if fields:
                try: addresses.append(ipaddress.ip_address(fields[0]))
                except ValueError: pass
    if not addresses or any(not address.is_global for address in addresses):
        raise ValueError("source resolves to a non-public IP address")

def retry_after_seconds(value, default=2.0, max_wait=300.0):
    """Parse Retry-After seconds or HTTP-date, with an environment-specific cap."""
    if not value:
        return float(default)
    try:
        return min(float(max_wait), max(1.0, float(value)))
    except (TypeError, ValueError):
        try:
            target = parsedate_to_datetime(value)
            if target.tzinfo is None:
                target = target.replace(tzinfo=timezone.utc)
            return min(float(max_wait), max(1.0, (target - datetime.now(timezone.utc)).total_seconds()))
        except (TypeError, ValueError, OverflowError):
            return float(default)


def host_wait_seconds(host, now=None):
    """Return remaining per-host minimum interval or shared Retry-After cooldown."""
    now = time.monotonic() if now is None else now
    interval = HOST_MIN_INTERVALS.get(host, HOST_MIN_INTERVAL)
    interval_wait = interval - (now - HOST_LAST_REQUEST.get(host, 0.0))
    cooldown_wait = HOST_COOLDOWN_UNTIL.get(host, 0.0) - now
    return max(0.0, interval_wait, cooldown_wait)


def extend_host_cooldown(host, delay, now=None):
    """Publish a host-wide cooldown so concurrent workers cannot bypass Retry-After."""
    now = time.monotonic() if now is None else now
    HOST_COOLDOWN_UNTIL[host] = max(HOST_COOLDOWN_UNTIL.get(host, 0.0), now + max(0.0, delay))


def get(url, timeout=REQUEST_READ_TIMEOUT, headers=None):
    """Fetch HTTPS resources with bounded retries, per-host pacing and redirect validation."""
    current = url
    with requests.Session() as session:
        # Do not silently inherit arbitrary runner proxy settings.
        session.trust_env = False
        session.headers.update(HEADERS)
        if headers:
            session.headers.update(headers)
        for redirect_index in range(4):
            host = urlparse(current).hostname or ""
            with HOST_RATE_LOCK:
                host_lock = HOST_LOCKS.setdefault(host, threading.Lock())
            response = None
            last_error = None
            retries = TEST_REQUEST_RETRIES if COLLECTION_TEST_MODE else REQUEST_RETRIES
            for attempt in range(retries):
                with host_lock:
                    wait = host_wait_seconds(host)
                    if COLLECTION_TEST_MODE:
                        wait = min(wait, TEST_RETRY_AFTER_CAP_SECONDS)
                    if wait:
                        time.sleep(wait)
                    try:
                        with NETWORK_REQUEST_SLOTS:
                            validate_public_url(current)
                            request_started = time.monotonic()
                            response = session.get(
                                current,
                                timeout=(TEST_CONNECT_TIMEOUT if COLLECTION_TEST_MODE else REQUEST_CONNECT_TIMEOUT, min(TEST_READ_TIMEOUT, timeout) if COLLECTION_TEST_MODE else max(REQUEST_READ_TIMEOUT, min(timeout, 60))),
                                allow_redirects=False,
                            )
                        HOST_LAST_REQUEST[host] = time.monotonic()
                    except (requests.ConnectionError, requests.Timeout, OSError) as exc:
                        HOST_LAST_REQUEST[host] = time.monotonic()
                        last_error = exc
                        if attempt + 1 >= retries:
                            raise
                        backoff = min(1.0, 2.0 ** attempt) if COLLECTION_TEST_MODE else min(8.0, 2.0 ** attempt)
                        time.sleep(backoff)
                        continue
                    if response.status_code in (429, 500, 502, 503, 504):
                        fallback = (15.0 * (2 ** attempt)) if response.status_code == 429 else (2.0 ** attempt)
                        delay = retry_after_seconds(response.headers.get("Retry-After"), default=fallback, max_wait=TEST_RETRY_AFTER_CAP_SECONDS if COLLECTION_TEST_MODE else 300.0)
                        extend_host_cooldown(host, delay)
                        if COLLECTION_TEST_MODE and response.status_code == 429:
                            break
                        if attempt + 1 < retries:
                            response.close()
                            response = None
                            continue
                break
            if response is None:
                if last_error:
                    raise last_error
                raise requests.ConnectionError(f"request failed without response: {host}")
            if response.is_redirect:
                location = response.headers.get("Location")
                response.close()
                if not location:
                    raise ValueError("redirect response has no Location header")
                current = urljoin(current, location)
                if urlparse(current).scheme != "https":
                    raise ValueError("redirected to non-HTTPS URL")
                continue
            if response.status_code >= 400:
                body = re.sub(r"(?i)(bearer\\s+)[^\\s\\\"']+", r"\\1[redacted]", response.text[:1000])
                details = {
                    "status": response.status_code,
                    "host": host,
                    "content_type": response.headers.get("Content-Type", ""),
                    "server": response.headers.get("Server", ""),
                    "request_id": response.headers.get("X-Request-ID") or response.headers.get("X-Request-Id") or response.headers.get("X-Amz-Cf-Id", ""),
                    "retry_after": response.headers.get("Retry-After", ""),
                    "elapsed_ms": round((time.monotonic() - request_started) * 1000),
                    "body": body,
                }
                response.close()
                raise requests.HTTPError("HTTP request failed: " + json.dumps(details, ensure_ascii=False))
            return response
    raise ValueError("too many HTTPS redirects")


def load_schools():
    obj = json.loads((ROOT / "Data/key-universities.json").read_text("utf-8"))
    schools = obj.get("universities", [])
    if len(schools) != 112:
        raise ValueError(f"expected 112 schools, got {len(schools)}")
    base = json.loads((ROOT / "Data/universities.json").read_text("utf-8"))
    by_name = {x.get("Name"): x for x in base}
    for school in schools:
        fallback = by_name.get(school.get("name"), {})
        school["location"] = fallback.get("Location") or school.get("province") or ""
        school["fallbackDescription"] = fallback.get("Description") or ""
        if not school.get("officialHomepage"):
            school["officialHomepage"] = fallback.get("Source")
    return schools

def wiki_hit_is_relevant(school_name, hit):
    """Reject loosely related Wikipedia search hits; exact school titles are preferred."""
    title = BeautifulSoup(hit.get("title", ""), "html.parser").get_text(" ", strip=True).strip()
    if title == school_name:
        return True
    if school_name not in title:
        return False
    snippet = BeautifulSoup(hit.get("snippet", ""), "html.parser").get_text(" ", strip=True)
    context_without_school_name = (title + " " + snippet).replace(school_name, " ")
    return bool(WIKI_INSTITUTION.search(context_without_school_name)) and not bool(WIKI_UNRELATED.search(title))


def image_metadata_allowed(title, description=""):
    """Metadata-only image relevance/person filter; does not inspect image pixels."""
    text = " ".join((title or "", description or ""))
    return not BLOCK.search(text) and not NON_PHOTO.search(text) and not PERSON_OR_EVENT.search(text) and bool(CAMPUS_SCENE.search(text))


MONOROLL_NON_CAMPUS_ENTITY = re.compile(
    r"出版社|出版集团|校友会|校友组织|医院|附属医院|医学院附属|"
    r"university press|academic press|publishing(?: group)?|alumni(?: association| network)?|hospital",
    re.I,
)

def monoroll_matches_school(title, school_name):
    """Accept only campus-titled records for the target school, not related organizations."""
    normalized_title = re.sub(r"\s+", " ", (title or "").casefold()).strip()
    normalized_school = re.sub(r"\s+", " ", (school_name or "").casefold()).strip()
    if not normalized_school or normalized_school not in normalized_title:
        return False
    if MONOROLL_NON_CAMPUS_ENTITY.search(normalized_title):
        return False
    return True


def text_sources(school):
    result = {"name": school["name"], "province": school.get("province") or "", "city": school.get("location") or "",
              "concise": "", "full": school.get("fallbackDescription") or "", "sources": [], "translation_pending": True}
    urls = []
    if school.get("officialHomepage"): urls.append(school["officialHomepage"])
    for url in urls:
        try:
            soup = BeautifulSoup(get(url, timeout=30).text, "html.parser")
            meta = soup.find("meta", attrs={"name": re.compile("description", re.I)}) or soup.find("meta", attrs={"property": "og:description"})
            if meta and meta.get("content"):
                result["full"] = meta["content"].strip()
                result["sources"].append({"type":"official-homepage","url":url,"fetchedAt":int(time.time())})
                break
        except Exception as e:
            result["sources"].append({"type":"official-homepage","url":url,"error":str(e)[:240]})
    # Use MediaWiki Action API rather than scraping rendered article HTML.
    # Chinese Wikipedia is preferred; English Wikipedia is a supplementary fallback.
    wiki_sources = [
        ("zh-wikipedia", "https://zh.wikipedia.org/w/api.php", "https://zh.wikipedia.org/wiki/"),
        ("en-wikipedia", "https://en.wikipedia.org/w/api.php", "https://en.wikipedia.org/wiki/"),
    ]
    for source_type, api, article_base in wiki_sources:
        try:
            search_params = {"action":"query","list":"search","srsearch":f'"{school["name"]}"',
                             "srlimit":5,"format":"json"}
            search_data = get(api + "?" + requests.compat.urlencode(search_params)).json()
            hits = search_data.get("query",{}).get("search",[])
            if not hits:
                continue
            hit = next((x for x in hits if x.get("title","").strip() == school["name"]),
                       next((x for x in hits if wiki_hit_is_relevant(school["name"], x)), None))
            if not hit:
                continue
            title = hit["title"]
            page_params = {"action":"query","prop":"extracts|info","exintro":1,"explaintext":1,
                           "exsentences":8,"inprop":"url","titles":title,"format":"json"}
            page_data = get(api + "?" + requests.compat.urlencode(page_params)).json()
            pages = page_data.get("query",{}).get("pages",{})
            page = next(iter(pages.values()), {})
            summary = re.sub(r"\s+", " ", page.get("extract","")).strip()
            if not summary:
                continue
            result["full"] = (result["full"] + ("\n\n" if result["full"] else "") + summary).strip()
            result["sources"].append({"type":source_type,"title":title,
                "url":page.get("fullurl") or article_base + quote(title.replace(" ","_")),
                "language":"zh" if source_type == "zh-wikipedia" else "en",
                "fetchedAt":int(time.time())})
            break
        except Exception as e:
            result["sources"].append({"type":source_type,"url":api,"error":str(e)[:240]})
    baike = "https://baike.baidu.com/item/" + quote(school["name"])
    try:
        soup = BeautifulSoup(get(baike).text, "html.parser")
        node = soup.select_one(".lemma-summary") or soup.select_one("[class*=lemmaSummary]")
        summary = node.get_text(" ", strip=True) if node else ""
        page_title = soup.title.get_text(" ", strip=True) if soup.title else ""
        if summary and (not page_title or school["name"] in page_title):
            result["full"] = (summary + ("\n\n" + result["full"] if result["full"] else "")).strip()
            result["sources"].append({"type":"baidu-baike","url":baike,"fetchedAt":int(time.time())})
    except Exception as e:
        result["sources"].append({"type":"baidu-baike","url":baike,"error":str(e)[:240]})
    clean = re.sub(r"\s+", "", result["full"])
    result["concise"] = clean[:80]
    return result

def official_candidates(school):
    urls = list(school.get("officialImagePages") or [])
    if school.get("officialHomepage"): urls.insert(0, school["officialHomepage"])
    found = []
    prohibited = ("禁止转载", "禁止下载", "未经许可不得使用", "不得转载", "禁止复制")
    for page in dict.fromkeys(urls):
        try:
            soup = BeautifulSoup(get(page, timeout=45).text, "html.parser")
            page_text = soup.get_text(" ", strip=True)
            if any(term in page_text for term in prohibited): continue
            for img in soup.find_all("img"):
                src = img.get("data-src") or img.get("src") or img.get("data-original")
                if not src: continue
                title = " ".join([img.get("alt",""), img.get("title",""), Path(urlparse(src).path).name])
                # Only image-local metadata is evidence; page titles can incorrectly bless unrelated images.
                if not image_metadata_allowed(title): continue
                found.append({"title":title or school["name"]+" 校园图片","url":urljoin(page,src),"page":page,
                              "license":"undocumented","redistributable":False,"sourceType":"official-site"})
        except Exception as exc:
            raise RuntimeError(f"official image page failed ({page}): {exc}") from exc
    return found

# Canonical English names improve Commons/Openverse/Archive/LOC discovery.
# Do not use "National Tsing Hua University": it is a different university in Taiwan.
SCHOOL_SEARCH_ALIASES = {
    "清华大学": ["Tsinghua University"],
    "北京理工大学": ["Beijing Institute of Technology"],
    "浙江大学": ["Zhejiang University"],
    "武汉大学": ["Wuhan University"],
    "四川大学": ["Sichuan University"],
}


def school_search_names(school):
    name = school.get("name", "").strip()
    return list(dict.fromkeys([name] + SCHOOL_SEARCH_ALIASES.get(name, [])))


def commons_candidates(school):
    api = "https://commons.wikimedia.org/w/api.php"
    terms=[]
    for name in school_search_names(school):
        terms.extend([
            f'"{name}" campus',
            f'"{name}" 校园' if name == school.get("name") else f'"{name}" university',
            f'"{name}" university building',
            f'"{name}" university landscape',
            f'"{name}" campus architecture',
            f'"{name}" campus scenery'
        ])
    out=[]
    seen=set()
    for query in terms:
        params={"action":"query","format":"json","generator":"search","gsrsearch":query,
                "gsrnamespace":6,"gsrlimit":30,"prop":"imageinfo","iiprop":"url|extmetadata",
                "iiurlwidth":2400}
        data=get(api+"?"+requests.compat.urlencode(params)).json()
        for page in (data.get("query",{}).get("pages",{}) or {}).values():
            title=page.get("title","")
            info=(page.get("imageinfo") or [{}])[0]
            meta=info.get("extmetadata",{})
            if title in seen or not image_metadata_allowed(title): continue
            license_name=meta.get("LicenseShortName",{}).get("value","")
            artist=BeautifulSoup(meta.get("Artist",{}).get("value",""),"html.parser").get_text(" ",strip=True)
            if license_name not in LICENSES: continue
            if license_name.startswith(("CC BY","CC BY-SA")) and not artist: continue
            image_url=info.get("thumburl") or info.get("url")
            if not image_url: continue
            seen.add(title)
            out.append({"title":title,"url":image_url,"page":info.get("descriptionurl"),
                        "license":license_name,"licenseUrl":meta.get("LicenseUrl",{}).get("value",""),
                        "artist":artist,"redistributable":True,"sourceType":"wikimedia-commons"})
            if len(out)>=60: return out
    return out

def internet_archive_candidates(school):
    api="https://archive.org/advancedsearch.php"
    out=[]
    seen_identifiers=set()
    names=school_search_names(school)
    query_terms=[]
    for name in names:
        query_terms.append(f'(title:("{name}") OR description:("{name}"))')
    query="("+" OR ".join(query_terms)+") AND (title:(campus OR university OR school OR library OR architecture) OR description:(campus OR university OR school OR library OR architecture)) AND mediatype:(image)"
    params={"q":query,"fl[]":["identifier","title","description"],"rows":60,"page":1,"output":"json"}
    data=get(api+"?"+requests.compat.urlencode(params,doseq=True)).json()
    for item in data.get("response",{}).get("docs",[]):
        identifier=item.get("identifier","")
        if not identifier or identifier in seen_identifiers: continue
        seen_identifiers.add(identifier)
        metadata=get(f"https://archive.org/metadata/{identifier}").json()
        meta=metadata.get("metadata",{})
        rights=str(meta.get("licenseurl") or meta.get("rights") or "").strip()
        license_map={
            "https://creativecommons.org/publicdomain/zero/1.0/":"CC0",
            "http://creativecommons.org/publicdomain/zero/1.0/":"CC0",
            "https://creativecommons.org/licenses/by/4.0/":"CC BY 4.0",
            "https://creativecommons.org/licenses/by-sa/4.0/":"CC BY-SA 4.0",
            "https://creativecommons.org/licenses/by/3.0/":"CC BY 3.0",
            "https://creativecommons.org/licenses/by-sa/3.0/":"CC BY-SA 3.0",
            "https://creativecommons.org/publicdomain/mark/1.0/":"Public domain"
        }
        license_name=license_map.get(rights,"")
        if license_name not in LICENSES: continue
        creator=meta.get("creator","")
        if isinstance(creator,list): creator=", ".join(str(x) for x in creator)
        files=metadata.get("files",[])
        for file in files:
            name=file.get("name","")
            if not re.search(r"\.(?:jpe?g|png|webp)$",name,re.I): continue
            title=" ".join([str(item.get("title","")),str(item.get("description","")),name])
            if not image_metadata_allowed(title): continue
            out.append({"title":str(item.get("title") or name),
                "url":f"https://archive.org/download/{identifier}/{requests.utils.quote(name)}",
                "page":f"https://archive.org/details/{identifier}","license":license_name,
                "licenseUrl":rights,"artist":str(creator),"redistributable":True,
                "sourceType":"internet-archive"})
            if len(out)>=30: return out
    return out

def loc_candidates(school):
    """Search Library of Congress photos; accept only explicit, whitelisted item-level licenses."""
    api = "https://www.loc.gov/photos/"
    license_map = {
        "cc0": "CC0", "cc0 1.0": "CC0", "public domain": "Public domain",
        "cc by 2.0": "CC BY 2.0", "cc by 3.0": "CC BY 3.0", "cc by 4.0": "CC BY 4.0",
        "cc by-sa 2.0": "CC BY-SA 2.0", "cc by-sa 3.0": "CC BY-SA 3.0", "cc by-sa 4.0": "CC BY-SA 4.0",
        "https://creativecommons.org/publicdomain/zero/1.0/": "CC0",
        "https://creativecommons.org/licenses/by/2.0/": "CC BY 2.0",
        "https://creativecommons.org/licenses/by/3.0/": "CC BY 3.0",
        "https://creativecommons.org/licenses/by/4.0/": "CC BY 4.0",
        "https://creativecommons.org/licenses/by-sa/2.0/": "CC BY-SA 2.0",
        "https://creativecommons.org/licenses/by-sa/3.0/": "CC BY-SA 3.0",
        "https://creativecommons.org/licenses/by-sa/4.0/": "CC BY-SA 4.0",
    }
    out = []
    seen_items = set()
    for name in school_search_names(school):
        params = {"q": f'"{name}" campus architecture university building', "fo": "json", "c": 30}
        data = get(api + "?" + requests.compat.urlencode(params)).json()
        for item in data.get("results", []):
            item_key = str(item.get("id") or item.get("url") or item.get("title") or "")
            if item_key in seen_items:
                continue
            seen_items.add(item_key)
            rights = str(item.get("rights") or item.get("rights_statement") or "").strip().lower()
            license_name = license_map.get(rights)
            if license_name not in LICENSES:
                continue
            title = str(item.get("title") or "")
            description = str(item.get("description") or "")
            if not image_metadata_allowed(title, description):
                continue
            images = item.get("image_url") or item.get("image_urls") or []
            if isinstance(images, str):
                images = [images]
            image_url = next((value for value in reversed(images) if isinstance(value, str) and value.startswith("https://")), "")
            if not image_url:
                continue
            creator = item.get("contributor") or item.get("creator") or ""
            if isinstance(creator, list):
                creator = ", ".join(str(value) for value in creator)
            if license_name.startswith(("CC BY", "CC BY-SA")) and not creator:
                continue
            out.append({
                "title": title, "url": image_url, "page": item.get("url") or item.get("id"),
                "license": license_name, "licenseUrl": rights, "artist": str(creator),
                "redistributable": True, "sourceType": "loc",
            })
            if len(out) >= 30:
                return out
    return out


def openverse_candidates(school):
    api = "https://api.openverse.org/v1/images/"
    out=[]
    seen=set()
    # Search both the local-language name and known canonical English aliases.
    # Anonymous Openverse requests are capped at 20 results per page.
    for name in school_search_names(school):
      for query in (f'"{name}" campus architecture building library gate', f'"{name}" campus landscape courtyard garden lake'):
        params = {"q": query + " -portrait -crowd -people -poster",
                  "license": "cc0,by,by-sa,pdm", "page_size": 20}
        data=get(api + "?" + requests.compat.urlencode(params)).json()
        for item in data.get("results",[]):
            title = " ".join([item.get("title",""), item.get("description","")])
            if not image_metadata_allowed(title): continue
            candidate_key=item.get("url") or item.get("thumbnail") or item.get("foreign_landing_url")
            if candidate_key and candidate_key in seen: continue
            license_code=item.get("license","").lower()
            version=item.get("license_version") or "4.0"
            license_name={"cc0":"CC0","pdm":"Public domain","by":f"CC BY {version}","by-sa":f"CC BY-SA {version}"}.get(license_code,"")
            if license_name not in LICENSES: continue
            artist=item.get("creator") or ""
            if license_code in ("by","by-sa") and not artist: continue
            out.append({"title":item.get("title") or school["name"]+" campus photo",
                        "url":item.get("url") or item.get("thumbnail"),
                        "page":item.get("foreign_landing_url") or item.get("detail_url"),
                        "license":license_name,"licenseUrl":item.get("license_url",""),
                        "artist":artist,"redistributable":True,"sourceType":"openverse"})
            if candidate_key: seen.add(candidate_key)
    return out


def flickr_candidates(school):
    """Search Flickr public photos; require an API key and item-level CC0/CC BY rights."""
    api_key = os.environ.get("FLICKR_API_KEY", "").strip()
    if not api_key:
        return []
    api = "https://www.flickr.com/services/rest/"
    license_map = {
        "4": "CC BY 2.0", "5": "CC BY-SA 2.0",
        "9": "CC0", "10": "CC BY 4.0", "11": "CC BY-SA 4.0",
    }
    license_url_map = {
        "CC BY 2.0": "https://creativecommons.org/licenses/by/2.0/",
        "CC BY-SA 2.0": "https://creativecommons.org/licenses/by-sa/2.0/",
        "CC0": "https://creativecommons.org/publicdomain/zero/1.0/",
        "CC BY 4.0": "https://creativecommons.org/licenses/by/4.0/",
        "CC BY-SA 4.0": "https://creativecommons.org/licenses/by-sa/4.0/",
    }
    out, seen = [], set()
    for name in school_search_names(school):
        params = {
            "method": "flickr.photos.search", "api_key": api_key,
            "format": "json", "nojsoncallback": 1,
            "text": f'"{name}" campus architecture landscape',
            "license": ",".join(license_map), "media": "photos",
            "content_type": 1, "sort": "relevance", "per_page": 30,
            "extras": "description,license,owner_name,url_c,url_l,url_o",
        }
        data = get(api + "?" + requests.compat.urlencode(params)).json()
        if data.get("stat") != "ok":
            raise RuntimeError("Flickr API returned an unsuccessful response")
        for photo in data.get("photos", {}).get("photo", []):
            photo_id = str(photo.get("id") or "")
            if not photo_id or photo_id in seen:
                continue
            title = str(photo.get("title") or "")
            description = photo.get("description", {})
            if isinstance(description, dict):
                description = description.get("_content", "")
            combined = " ".join((title, str(description)))
            if not image_metadata_allowed(combined):
                continue
            license_name = license_map.get(str(photo.get("license", "")))
            artist = str(photo.get("ownername") or "")
            if license_name not in LICENSES:
                continue
            if license_name.startswith(("CC BY", "CC BY-SA")) and not artist:
                continue
            image_url = next((photo.get(key) for key in ("url_l", "url_o", "url_c")
                              if str(photo.get(key, "")).startswith("https://")), "")
            if not image_url:
                continue
            seen.add(photo_id)
            out.append({
                "title": title, "url": image_url,
                "page": f"https://www.flickr.com/photos/{photo.get('owner')}/{photo_id}",
                "license": license_name,
                "licenseUrl": license_url_map[license_name],
                "artist": artist, "redistributable": True, "sourceType": "flickr",
            })
            if len(out) >= 30:
                return out
    return out


def europeana_candidates(school):
    """Search Europeana's explicitly open-reuse image records; API key is optional."""
    api_key = os.environ.get("EUROPEANA_API_KEY", "").strip()
    if not api_key:
        return []
    api = "https://api.europeana.eu/record/v2/search.json"
    license_map = {
        "http://creativecommons.org/publicdomain/zero/1.0/": "CC0",
        "https://creativecommons.org/publicdomain/zero/1.0/": "CC0",
        "http://creativecommons.org/publicdomain/mark/1.0/": "Public domain",
        "https://creativecommons.org/publicdomain/mark/1.0/": "Public domain",
        "http://creativecommons.org/licenses/by/4.0/": "CC BY 4.0",
        "https://creativecommons.org/licenses/by/4.0/": "CC BY 4.0",
        "http://creativecommons.org/licenses/by-sa/4.0/": "CC BY-SA 4.0",
        "https://creativecommons.org/licenses/by-sa/4.0/": "CC BY-SA 4.0",
    }
    out, seen = [], set()
    for name in school_search_names(school):
        params = {
            "query": f'"{name}" AND (campus OR university OR college)',
            "reusability": "open", "media": "true", "thumbnail": "true",
            "rows": 30, "wskey": api_key,
        }
        data = get(api + "?" + requests.compat.urlencode(params)).json()
        for item in data.get("items", []):
            item_id = str(item.get("id") or item.get("guid") or "")
            if not item_id or item_id in seen:
                continue
            title_value = item.get("title") or [""]
            title = str(title_value[0] if isinstance(title_value, list) else title_value)
            descriptions = item.get("dcDescription") or []
            description = " ".join(str(x) for x in descriptions) if isinstance(descriptions, list) else str(descriptions)
            if not image_metadata_allowed(title, description):
                continue
            rights_value = item.get("edmRights") or [""]
            rights = str(rights_value[0] if isinstance(rights_value, list) else rights_value)
            license_name = license_map.get(rights)
            if license_name not in LICENSES:
                continue
            creator_value = item.get("dcCreator") or []
            artist = ", ".join(str(x) for x in creator_value) if isinstance(creator_value, list) else str(creator_value)
            if license_name.startswith(("CC BY", "CC BY-SA")) and not artist:
                continue
            image_value = item.get("edmIsShownBy") or item.get("edmPreview") or ""
            if isinstance(image_value, list):
                image_value = next((value for value in image_value if str(value).startswith("https://")), "")
            image_url = str(image_value)
            if not image_url.startswith("https://"):
                continue
            seen.add(item_id)
            out.append({
                "title": title, "url": image_url,
                "page": item.get("guid") or f"https://www.europeana.eu/item{quote(item_id.lstrip('/'), safe='/')}",
                "license": license_name, "licenseUrl": rights, "artist": artist,
                "redistributable": True, "sourceType": "europeana",
            })
            if len(out) >= 30:
                return out
    return out


def smithsonian_candidates(school):
    """Search Smithsonian Open Access; only records explicitly marked CC0 are accepted."""
    api_key = os.environ.get("SMITHSONIAN_API_KEY", "").strip()
    if not api_key:
        return []
    api = "https://api.si.edu/openaccess/api/v1.0/search"
    out, seen = [], set()
    for name in school_search_names(school):
        params = {
            "q": f'"{name}" AND (campus OR university OR college)',
            "rows": 30, "api_key": api_key,
        }
        data = get(api + "?" + requests.compat.urlencode(params)).json()
        for row in data.get("response", {}).get("rows", []):
            content = row.get("content", {})
            descriptive = content.get("descriptiveNonRepeating", {})
            usage = str(descriptive.get("online_media", {}).get("usage", "") or
                        content.get("freetouse", "")).strip().lower()
            if usage not in {"cc0", "true", "yes"}:
                continue
            title = str(content.get("descriptiveNonRepeating", {}).get("title", {}).get("content", "")
                        if isinstance(content.get("descriptiveNonRepeating", {}).get("title"), dict)
                        else content.get("descriptiveNonRepeating", {}).get("title", ""))
            if not image_metadata_allowed(title):
                continue
            media = descriptive.get("online_media", {}).get("media", [])
            if isinstance(media, dict):
                media = [media]
            image_url = next((str(x.get("content") or "") for x in media
                              if str(x.get("content") or "").startswith("https://")), "")
            if not image_url:
                continue
            record_id = str(row.get("id") or image_url)
            if record_id in seen:
                continue
            seen.add(record_id)
            out.append({
                "title": title, "url": image_url,
                "page": f"https://www.si.edu/object/{record_id}",
                "license": "CC0", "licenseUrl": "https://creativecommons.org/publicdomain/zero/1.0/",
                "artist": "", "redistributable": True, "sourceType": "smithsonian-open-access",
            })
            if len(out) >= 30:
                return out
    return out


_MONOROLL_CACHE = None
def cleveland_museum_candidates(school):
    """Search Cleveland Museum of Art CC0 records without an API key."""
    api = "https://openaccess-api.clevelandart.org/api/artworks/"
    out = []
    seen = set()
    for name in school_search_names(school):
        params = {"q": f'"{name}" campus university college library architecture',
                  "cc0": 1, "has_image": 1, "limit": 50}
        data = get(api + "?" + requests.compat.urlencode(params)).json()
        for item in data.get("data", []):
            title = str(item.get("title") or "")
            description = str(item.get("description") or "")
            if not image_metadata_allowed(title, description):
                continue
            if str(item.get("share_license_status") or "").upper() != "CC0":
                continue
            web_image = item.get("images", {}).get("web", {}) if isinstance(item.get("images"), dict) else {}
            image_url = web_image.get("url") or item.get("web_image")
            if not image_url or not str(image_url).startswith("https://"):
                continue
            key = str(item.get("id") or image_url)
            if key in seen:
                continue
            seen.add(key)
            creators = item.get("creators") or []
            artist = ", ".join(
                str(value.get("description") or value.get("name") or "")
                for value in creators if isinstance(value, dict)
            )
            out.append({
                "title": title, "url": image_url,
                "page": item.get("url") or f"https://www.clevelandart.org/art/{item.get('accession_number', '')}",
                "license": "CC0", "licenseUrl": "https://creativecommons.org/publicdomain/zero/1.0/",
                "artist": artist, "redistributable": True, "sourceType": "cleveland-museum",
            })
            if len(out) >= 30:
                return out
    return out


def art_institute_candidates(school):
    """Search Art Institute of Chicago public-domain artworks without an API key."""
    api = "https://api.artic.edu/api/v1/artworks/search"
    out = []
    seen = set()
    fields = "id,title,image_id,is_public_domain,artist_title,thumbnail,api_link"
    for name in school_search_names(school):
        params = {
            "q": f'"{name}" campus university college library architecture',
            "query[term][is_public_domain]": "true",
            "limit": 50,
            "fields": fields,
        }
        data = get(api + "?" + requests.compat.urlencode(params),
                   headers={"AIC-User-Agent": "ClassIsland-UniversityWallpaper (https://github.com/Vertors-awa/ClassIsland-UniversityWallpaper-)"}).json()
        for item in data.get("data", []):
            title = str(item.get("title") or "")
            description = str((item.get("thumbnail") or {}).get("alt_text") or "")
            if item.get("is_public_domain") is not True:
                continue
            if not item.get("image_id") or not image_metadata_allowed(title, description):
                continue
            key = str(item.get("id") or item.get("image_id"))
            if key in seen:
                continue
            seen.add(key)
            image_url = f"https://www.artic.edu/iiif/2/{item['image_id']}/full/1686,/0/default.jpg"
            out.append({
                "title": title, "url": image_url,
                "page": item.get("api_link") or f"https://www.artic.edu/artworks/{item.get('id')}",
                "license": "Public domain", "licenseUrl": "https://www.artic.edu/about-us/terms-and-conditions",
                "artist": str(item.get("artist_title") or ""),
                "redistributable": True, "sourceType": "art-institute-chicago",
            })
            if len(out) >= 30:
                return out
    return out


def monoroll_candidates(school):
    global _MONOROLL_CACHE
    if _MONOROLL_CACHE is None:
        try:
            module=get("https://exam.thisis.host/monoroll.js").text
            if "galleryCollections" not in module or "https://ooo.0x0.ooo/202" not in module:
                _MONOROLL_CACHE=[]
            else:
                gallery=get("https://exam.thisis.host/config/gallery.js").text
                matches=re.finditer(r'\[\s*"(?P<author>(?:\\.|[^"])*)"\s*,\s*"(?P<name>(?:\\.|[^"])*)"\s*,\s*"(?P<path>(?:\\.|[^"])*)"\s*\]',gallery)
                _MONOROLL_CACHE=[]
                for match in matches:
                    author=json.loads('"' + match.group("author") + '" ')
                    name=json.loads('"' + match.group("name") + '" ')
                    path=json.loads('"' + match.group("path") + '" ')
                    if author and name and re.fullmatch(r"2/\d{2}/\d{2}/[A-Za-z0-9]+",path):
                        _MONOROLL_CACHE.append({"title":name,"url":"https://ooo.0x0.ooo/202"+path+".jpg",
                            "page":"https://thisis.host/monoroll/","license":"CC BY-NC-SA 4.0",
                            "licenseUrl":"https://creativecommons.org/licenses/by-nc-sa/4.0/deed.zh",
                            "artist":author,"redistributable":False,"sourceType":"monoroll"})
        except Exception as exc:
            _MONOROLL_CACHE=[]
            raise RuntimeError(f"MonoRoll source failed: {exc}") from exc
    return [x for x in _MONOROLL_CACHE if image_metadata_allowed(x.get("title", "")) and
            monoroll_matches_school(x.get("title", ""), school["name"])][:10]

def perceptual_image_hash(path):
    """Return a 64-bit average hash for visual near-duplicate detection."""
    image = Image.open(path).convert("L").resize((8, 8))
    pixels = list(image.getdata())
    average = sum(pixels) / max(1, len(pixels))
    value = 0
    for index, pixel in enumerate(pixels):
        if pixel >= average:
            value |= 1 << index
    return value


def remove_visual_duplicates(items, max_hamming_distance=5):
    """Keep the highest-quality representative of visually near-identical images."""
    ordered = sorted(items, key=lambda item: item.get("qualityScore", 0), reverse=True)
    kept = []
    hashes = []
    seen_urls = set()
    for item in ordered:
        url = item.get("url", "")
        if url and url in seen_urls:
            continue
        path = ROOT / item.get("file", "")
        try:
            fingerprint = perceptual_image_hash(path)
        except Exception:
            # Invalid/unreadable images fail closed instead of entering the gallery.
            continue
        if any((fingerprint ^ prior).bit_count() <= max_hamming_distance for prior in hashes):
            continue
        kept.append(item)
        hashes.append(fingerprint)
        if url:
            seen_urls.add(url)
    return kept


def quality_score(item):
    width=int(item.get("width",0)); height=int(item.get("height",0))
    pixels=width*height
    resolution=min(1.0,pixels/(1920*1080))*65
    ratio=width/max(1,height)
    aspect=15 if 1.45 <= ratio <= 2.0 else (8 if 1.2 <= ratio <= 2.2 else 0)
    source=10 if item.get("sourceType")=="wikimedia-commons" else (8 if item.get("sourceType")=="openverse" else 5)
    penalty=(15 if PROMO.search(item.get("title","")) else 0) + (22 if PERSON_OR_EVENT.search(item.get("title","")) else 0)
    scenic_bonus=12 if re.search(r"风景|景观|全景|建筑|教学楼|图书馆|校门|广场|庭院|湖|林荫道|landscape|scenic|architecture|building|library|gate|courtyard|garden|panorama|quad", item.get("title",""), re.I) else 0
    return max(0,min(100,int(resolution+aspect+source+scenic_bonus-penalty)))

def validate_existing_image(path, item):
    if not image_metadata_allowed(item.get("title", "")) or item.get("license") not in LICENSES: return False
    try:
        payload=path.read_bytes()
        expected_sha=item.get("sha256")
        actual_sha=hashlib.sha256(payload).hexdigest()
        if expected_sha:
            if not re.fullmatch(r"[0-9a-fA-F]{64}", str(expected_sha)): return False
            if actual_sha.lower()!=str(expected_sha).lower(): return False
        # Only images with a well-formed, matching digest may use the v3 fast path.
        # Legacy/missing-digest images must pass the full image inspection again.
        if item.get("filterVersion")=="campus-filter-v5" and expected_sha: return True
        image=Image.open(BytesIO(payload)); image.verify()
        image=Image.open(BytesIO(payload)); width,height=image.size
        if width<1280 or height<720: return False
        if image.mode in ("RGBA","LA"):
            alpha=image.getchannel("A")
            transparent=sum(1 for value in alpha.resize((64,64)).getdata() if value<32)/4096
            if transparent>0.12 and 0.72<=width/max(1,height)<=1.35: return False
        rgb=image.convert("RGB")
        try:
            import cv2, numpy as np
            if cv2.QRCodeDetector().detect(np.array(rgb))[0]: return False
        except ImportError: pass
        try:
            import pytesseract
            data=pytesseract.image_to_data(rgb,lang="chi_sim+eng",config="--psm 11",output_type=pytesseract.Output.DICT,timeout=8)
            words=[w.strip() for w,conf in zip(data.get("text",[]),data.get("conf",[])) if w.strip() and float(conf)>=45]
            if len(words)>=48 and sum(len(w) for w in words)>=180: return False
        except Exception: pass
        return True
    except Exception:
        return False

def inspect_download(candidate, school, dest):
    global VISION_AUDIT_SECONDS
    if not candidate.get("redistributable"): return None
    url=candidate.get("url","")
    if not url.startswith("https://") or BLOCK.search(url): return None
    try:
        raw=get(url, timeout=12).content
        if len(raw)>20*1024*1024: return None
        original=Image.open(BytesIO(raw))
        original.verify()
        original=Image.open(BytesIO(raw))
        w,h=original.size
        if w<1280 or h<720: return None
        if original.mode in ("RGBA","LA"):
            alpha=original.getchannel("A")
            transparent=sum(1 for value in alpha.resize((64,64)).getdata() if value < 32) / 4096
            if transparent > 0.12 and 0.72 <= w/max(1,h) <= 1.35: return None
        image=original.convert("RGB")
        # OCR rejects text-dense posters/screenshots while retaining ordinary campus signage.
        # OCR and QR inspection are CPU-bound; never run more than CPU_WORKERS at once.
        with CPU_PROCESSING:
            try:
                import pytesseract
                data=pytesseract.image_to_data(image,lang="chi_sim+eng",config="--psm 11",output_type=pytesseract.Output.DICT,timeout=8)
                words=[word.strip() for word,confidence in zip(data.get("text",[]),data.get("conf",[]))
                       if word.strip() and float(confidence) >= 45]
                if len(words) >= 48 and sum(len(word) for word in words) >= 180: return None
                # Reject signboards/nameplates dominated by readable text, but do not
                # reject ordinary campus scenes for a small amount of incidental signage.
                if len(words) >= 4 and sum(len(word) for word in words) >= 12:
                    boxes = [(int(w), int(h)) for w,h,word,confidence in zip(
                        data.get("width",[]), data.get("height",[]), data.get("text",[]), data.get("conf",[])
                    ) if word.strip() and float(confidence) >= 60]
                    text_area = sum(max(0,w) * max(0,h) for w,h in boxes)
                    if text_area / max(1, image.width * image.height) >= 0.18:
                        return None
            except Exception:
                pass
            # QR detection is an additional hard rejection when OpenCV is available.
            try:
                import cv2, numpy as np
                detector=cv2.QRCodeDetector()
                if detector.detect(np.array(image))[0]: return None
            except ImportError: pass
        # Model inspection runs after deterministic checks and before saving bytes.
        # Review/reject/error all fail closed; only a confident campus-scene result passes.
        if VISION_MODEL_ENABLED:
            vision_started = time.monotonic()
            try:
                verdict, vision_reason, vision_scores = inspect_with_vision_model(image)
            except Exception as exc:
                with VISION_AUDIT_LOCK:
                    VISION_AUDIT_COUNTS["error"] += 1
                    VISION_AUDIT_RECORDS.append({
                        "title": candidate.get("title", ""),
                        "sourceType": candidate.get("sourceType", ""),
                        "verdict": "error",
                        "reason": f"{type(exc).__name__}: {exc}"[:240],
                    })
                return None
            vision_elapsed = time.monotonic() - vision_started
            sweep = evaluate_vision_thresholds(vision_scores) if (
                COLLECTION_TEST_MODE and VISION_SWEEP_ENABLED and VISION_AUDIT_PROFILE == "relaxed"
            ) else []
            sweep_file = None
            if verdict != "pass" and sweep and any(x["verdict"] == "pass" for x in sweep):
                # Lower-threshold candidates are quarantined under staging only;
                # they never enter the published university index.
                sweep_dir = DATA / "staging" / "vision-sweep" / dest.parent.name
                sweep_dir.mkdir(parents=True, exist_ok=True)
                sweep_digest = hashlib.sha256(raw).hexdigest()
                sweep_path = sweep_dir / (sweep_digest + ".jpg")
                image.save(sweep_path, "JPEG", quality=92, optimize=True)
                sweep_file = str(sweep_path.relative_to(ROOT)).replace("\\", "/")
            with VISION_AUDIT_LOCK:
                VISION_AUDIT_SECONDS += vision_elapsed
                for result in sweep:
                    bucket = VISION_SWEEP_COUNTS[f"{result['campusFloor']:.8f}"]
                    bucket[result["verdict"]] += 1
                VISION_AUDIT_RECORDS.append({
                    "title": candidate.get("title", ""),
                    "sourceType": candidate.get("sourceType", ""),
                    "verdict": verdict,
                    "reason": vision_reason,
                    "scores": vision_scores,
                    "thresholdSweep": sweep,
                    "quarantineFile": sweep_file,
                })
            if verdict != "pass":
                return None
            candidate["visionModel"] = VISION_MODEL_ID
            candidate["visionVerdict"] = verdict
            candidate["visionReason"] = vision_reason
            candidate["visionScores"] = vision_scores
        source_digest=hashlib.sha256(raw).hexdigest()
        path=dest/(source_digest+".jpg"); image.save(path,"JPEG",quality=92,optimize=True)
        file_digest=hashlib.sha256(path.read_bytes()).hexdigest()
        candidate.update({"id":source_digest[:20],"file":str(path.relative_to(ROOT)).replace("\\","/"),
                          "sourceSha256":source_digest,"sha256":file_digest,"bytes":path.stat().st_size,"width":w,"height":h,
                          "qualityScore":quality_score({**candidate,"width":w,"height":h}),"filterVersion":"campus-filter-v5"})
        return candidate
    except Exception:
        return None

def main():
    ap=argparse.ArgumentParser()
    ap.add_argument("--previous-dir")
    ap.add_argument("--school-ids", help="Comma-separated school IDs; omitted means all 112 schools")
    ap.add_argument("--data-dir", default="wallpaper-data", help="Output directory, relative to repository root")
    ap.add_argument("--test-mode", action="store_true", help="Use short network timeouts and fast-fail rate-limit handling for isolated sample tests")
    args=ap.parse_args()
    global COLLECTION_TEST_MODE
    COLLECTION_TEST_MODE = bool(args.test_mode)
    global DATA
    DATA=(ROOT / args.data_dir).resolve()
    if ROOT not in DATA.parents:
        raise ValueError("--data-dir must be a child directory of the repository root")
    schools=load_schools()
    if args.school_ids:
        requested=[x.strip() for x in args.school_ids.split(",") if x.strip()]
        if not requested or len(requested)!=len(set(requested)):
            raise ValueError("--school-ids must contain unique, non-empty IDs")
        by_id={x["id"]:x for x in schools}
        unknown=sorted(set(requested)-set(by_id))
        if unknown:
            raise ValueError("unknown school IDs: "+", ".join(unknown))
        schools=[by_id[x] for x in requested]
    stage=DATA/"staging"; stage.mkdir(parents=True,exist_ok=True)
    previous={}
    previous_root=Path(args.previous_dir) if args.previous_dir else None
    if previous_root and (previous_root/"index.json").exists():
        shutil.copy2(previous_root/"index.json",stage/"previous-index.json")
    if args.previous_dir:
        p=Path(args.previous_dir)/"index.json"
        if p.exists():
            try: previous={x["id"]:x for x in json.loads(p.read_text("utf-8")).get("universities",[])}
            except Exception: pass
    diagnostics=[]; records=[]; personal_records=[]
    progress_lock=threading.Lock(); progress={"completed":0}

    def write_json_atomic(path, payload):
        temporary = path.with_suffix(path.suffix + ".tmp")
        temporary.write_text(json.dumps(payload, ensure_ascii=False, indent=2), "utf-8")
        temporary.replace(path)

    def write_checkpoint():
        # Persist a coherent-enough snapshot after each completed school so an
        # Actions step timeout still leaves inspectable staging data for upload.
        with progress_lock:
            diagnostics_snapshot = list(diagnostics)
            records_snapshot = list(records)
            personal_snapshot = list(personal_records)
        with VISION_AUDIT_LOCK:
            vision_counts = dict(VISION_AUDIT_COUNTS)
            vision_records = list(VISION_AUDIT_RECORDS)
            sweep_counts = {key: dict(value) for key, value in VISION_SWEEP_COUNTS.items()}
            vision_audit_seconds = round(VISION_AUDIT_SECONDS, 3)
        index = {
            "schemaVersion": 1,
            "generatedAt": int(time.time()),
            "universityCount": len(records_snapshot),
            "universities": records_snapshot,
            "personalUseCatalog": personal_snapshot,
        }
        write_json_atomic(stage / "index.json", index)
        all_text_errors = sum(len(x.get("textSourceErrors", [])) for x in diagnostics_snapshot)
        all_source_errors = sum(len(x.get("sourceErrors", [])) for x in diagnostics_snapshot)
        image_source_errors_by_source = {}
        source_totals = {}
        for school_result in diagnostics_snapshot:
            for error in school_result.get("sourceErrors", []):
                source_name = error.get("source", "unknown")
                image_source_errors_by_source[source_name] = image_source_errors_by_source.get(source_name, 0) + 1
            for source_name, count in school_result.get("candidateCountsBySource", {}).items():
                source_totals[source_name] = source_totals.get(source_name, 0) + count
        source_status_names = sorted({
            source.get("status")
            for school in diagnostics_snapshot
            for source in school.get("sourceStatuses", [])
        })
        download_limit = min(MAX_IMAGE_DOWNLOADS_PER_SCHOOL, TEST_MAX_IMAGE_DOWNLOADS_PER_SCHOOL) if COLLECTION_TEST_MODE else MAX_IMAGE_DOWNLOADS_PER_SCHOOL
        diagnostics_payload = {
            "schoolsScanned": len(schools),
            "schoolsPublished": len(records_snapshot),
            "schoolsCompleted": len(diagnostics_snapshot),
            "schoolsFailed": sum(1 for x in diagnostics_snapshot if x.get("status") == "failed"),
            "partial": len(diagnostics_snapshot) < len(schools),
            "textSourceErrorCount": all_text_errors,
            "imageSourceErrorCount": all_source_errors,
            "imageSourceErrorsBySource": image_source_errors_by_source,
            "candidateCountsBySource": source_totals,
            "imageSourceStatusCounts": {
                status: sum(
                    1 for school in diagnostics_snapshot
                    for source in school.get("sourceStatuses", [])
                    if source.get("status") == status
                )
                for status in source_status_names
            },
            "imageDownloadLimitPerSchool": download_limit,
            "visionModel": {
                "enabled": VISION_MODEL_ENABLED,
                "model": VISION_MODEL_ID if VISION_MODEL_ENABLED else None,
                "promptVersion": VISION_PROMPT_VERSION if VISION_MODEL_ENABLED else None,
                "profile": VISION_AUDIT_PROFILE,
                "decisionVersion": "campus-v4-mobileclip2-softmax",
                "decisions": vision_counts,
                "sweepEnabled": bool(COLLECTION_TEST_MODE and VISION_SWEEP_ENABLED and VISION_AUDIT_PROFILE == "relaxed"),
                "thresholdSweepFloors": list(VISION_SWEEP_FLOORS) if COLLECTION_TEST_MODE and VISION_SWEEP_ENABLED else [],
                "thresholdSweepCounts": sweep_counts if COLLECTION_TEST_MODE and VISION_SWEEP_ENABLED else {},
                "inferenceSeconds": vision_audit_seconds,
            },
            "visionAudit": vision_records,
            "schools": sorted(diagnostics_snapshot, key=lambda x: x["id"]),
        }
        write_json_atomic(stage / "diagnostics.json", diagnostics_payload)

    def collect(s):
        sid=s["id"]; started=time.monotonic()
        print(f"[school:start] {s['name']} ({sid})",flush=True)
        out=DATA/"universities"/sid; images=out/"images"; images.mkdir(parents=True,exist_ok=True)
        stage_times={}
        stage_started=time.monotonic()
        text_future=submit_network(text_sources,s)
        source_functions=(official_candidates,commons_candidates,openverse_candidates,internet_archive_candidates,loc_candidates,cleveland_museum_candidates,art_institute_candidates,flickr_candidates,europeana_candidates,smithsonian_candidates,monoroll_candidates)
        source_futures=[submit_network(fn,s) for fn in source_functions]
        text=text_future.result()
        stage_times["text_seconds"]=round(time.monotonic()-stage_started,2)
        if previous_root:
            old_description=previous_root/"wallpaper-data"/"universities"/sid/"description.json"
            if old_description.is_file():
                try:
                    cached=json.loads(old_description.read_text("utf-8"))
                    if cached.get("concise")==text.get("concise") and cached.get("full")==text.get("full"):
                        text=cached
                except Exception: pass
        source_started=time.monotonic()
        candidates=[]
        source_errors=[]
        source_statuses=[]
        for fn,future in zip(source_functions,source_futures):
            source_one_started=time.monotonic()
            print(f"[source:start] {s['name']} {fn.__name__}",flush=True)
            try:
                source_items=future.result()
                candidates.extend(source_items)
                status="ok" if source_items else "empty"
                source_statuses.append({"source":fn.__name__,"status":status,"candidateCount":len(source_items),
                                        "elapsedSeconds":round(time.monotonic()-source_one_started,2)})
                print(f"[source:done] {s['name']} {fn.__name__} candidates={len(source_items)} elapsed={time.monotonic()-source_one_started:.1f}s",flush=True)
            except Exception as exc:
                print(f"[source:error] {s['name']} {fn.__name__} elapsed={time.monotonic()-source_one_started:.1f}s error={exc}",flush=True)
                source_errors.append({"source":fn.__name__,"error":str(exc)[:500]})
                source_statuses.append({"source":fn.__name__,"status":"error","candidateCount":0,
                                        "elapsedSeconds":round(time.monotonic()-source_one_started,2),"error":str(exc)[:500]})
        stage_times["candidate_sources_seconds"]=round(time.monotonic()-source_started,2)
        old=previous.get(sid,{})
        old_images=old.get("images",[])
        selected={}
        old_urls=set()
        for old_item in old_images:
            if not old_item.get("redistributable"): continue
            old_file = (previous_root / old_item.get("file","")) if previous_root else None
            if old_file and old_file.is_file() and validate_existing_image(old_file,old_item):
                local_file = images / old_file.name
                local_file.parent.mkdir(parents=True,exist_ok=True)
                if not local_file.exists(): shutil.copy2(old_file,local_file)
                retained=dict(old_item)
                retained["file"]=str(local_file.relative_to(ROOT)).replace("\\","/")
                retained["sourceSha256"]=retained.get("sourceSha256") or retained.get("sha256","")
                retained["sha256"]=hashlib.sha256(local_file.read_bytes()).hexdigest()
                retained["qualityScore"]=retained.get("qualityScore",quality_score(retained))
                retained["filterVersion"]="campus-filter-v5"
                old_urls.add(retained.get("url",""))
                for key in ("subjectFile","maskFile"):
                    if retained.get(key):
                        old_sidecar=previous_root/retained[key]
                        if old_sidecar.is_file():
                            new_sidecar=images/old_sidecar.name
                            if not new_sidecar.exists(): shutil.copy2(old_sidecar,new_sidecar)
                            retained[key]=str(new_sidecar.relative_to(ROOT)).replace("\\","/")
                selected[retained["id"]]=retained
        new_selected={}
        fresh_candidates=[]
        seen_urls=set(old_urls)
        for candidate in candidates:
            url=candidate.get("url","")
            if candidate.get("redistributable") and url and url not in seen_urls:
                seen_urls.add(url)
                fresh_candidates.append(candidate)
        download_limit = min(MAX_IMAGE_DOWNLOADS_PER_SCHOOL, TEST_MAX_IMAGE_DOWNLOADS_PER_SCHOOL) if COLLECTION_TEST_MODE else MAX_IMAGE_DOWNLOADS_PER_SCHOOL
        skipped_downloads=max(0,len(fresh_candidates)-download_limit)
        fresh_candidates=fresh_candidates[:download_limit]
        download_started=time.monotonic()
        futures=[submit_network(inspect_download,c,s,images) for c in fresh_candidates]
        for f in as_completed(futures):
            try:
                item=f.result()
                if item and item["id"] not in selected: new_selected[item["id"]]=item
            except Exception as exc:
                source_errors.append({"source":"image-download","error":str(exc)[:240]})
        stage_times["image_download_and_screen_seconds"]=round(time.monotonic()-download_started,2)
        # Re-screen all retained and newly downloaded assets under the current quality
        # threshold, then collapse exact-URL and perceptual near-duplicates.
        unique_images = remove_visual_duplicates(list(selected.values()) + list(new_selected.values()))
        selected = {item["id"]: item for item in unique_images if item in selected.values()}
        new_selected = {item["id"]: item for item in unique_images if item in new_selected.values()}
        gallery=sorted(selected.values(),key=lambda x:x.get("qualityScore",0),reverse=True)[:10]
        for item in sorted(new_selected.values(),key=lambda x:x.get("qualityScore",0),reverse=True):
            if len(gallery)<10:
                gallery.append(item)
                continue
            lowest=min(gallery,key=lambda x:x.get("qualityScore",0))
            if item.get("qualityScore",0)>lowest.get("qualityScore",0)+12:
                gallery.remove(lowest)
                gallery.append(item)
        gallery=sorted(gallery,key=lambda x:x.get("qualityScore",0),reverse=True)
        # Keep unlicensed source references separate; never package their image bytes.
        personal=[x for x in candidates if not x.get("redistributable")][:100]
        if personal: personal_records.append({"id":sid,"name":s["name"],"location":s.get("location") or "", "projects":s.get("projects",[]), "candidates":personal})
        text_path=out/"description.json"; text_path.write_text(json.dumps(text,ensure_ascii=False,indent=2),"utf-8")
        (out/"metadata.json").write_text(json.dumps({"id":sid,"name":s["name"],"projects":s.get("projects",[]),
            "personalUseCandidates":personal,"imageCount":len(gallery)},ensure_ascii=False,indent=2),"utf-8")
        source_counts = {}
        for candidate in candidates:
            source_name = candidate.get("sourceType", "unknown")
            source_counts[source_name] = source_counts.get(source_name, 0) + 1
        text_errors = [{"source":x.get("type","text-source"),"error":x.get("error","")}
                       for x in text.get("sources",[]) if x.get("error")]
        diagnostics.append({"id":sid,"name":s["name"],"candidateCount":len(candidates),
                            "candidateCountsBySource":source_counts,"downloadCandidates":len(fresh_candidates),
                            "skippedDownloadCandidates":skipped_downloads,"qualifiedCount":len(gallery),
                            "textSources":text["sources"],"textSourceErrors":text_errors,
                            "sourceErrors":source_errors,"sourceStatuses":source_statuses,"stageTimes":stage_times,
                            "status":"ok" if gallery else "no-qualified-public-image"})
        with progress_lock:
            progress["completed"] += 1
            done=progress["completed"]
        print(f"[school:done] {done}/{len(schools)} {s['name']} ({sid}) candidates={len(candidates)} licensed_images={len(gallery)} elapsed={time.monotonic()-started:.1f}s stageTimes={stage_times}",flush=True)
        if gallery:
            records.append({"id":sid,"name":s["name"],"province":s.get("province") or "", "location":s.get("location") or "",
                            "projects":s.get("projects",[]),"officialHomepage":s.get("officialHomepage") or "", "description":str((DATA/"universities"/sid/"description.json").relative_to(ROOT)).replace("\\\\","/"),
                            "images":gallery})
    # A single process-wide pool handles parallel source lookups and image downloads.
    # Request slots bound all outbound HTTP/DNS work; CPU OCR/QR remains separately throttled.
    global NETWORK_POOL
    def safe_collect(school):
        try:
            collect(school)
        except Exception as exc:
            sid=school.get("id","")
            with progress_lock:
                progress["completed"] += 1
                done=progress["completed"]
            diagnostics.append({"id":sid,"name":school.get("name",""),"candidateCount":0,"downloadCandidates":0,
                                "skippedDownloadCandidates":0,"qualifiedCount":0,"textSources":[],
                                "sourceErrors":[{"source":"school-pipeline","error":str(exc)[:500]}],
                                "stageTimes":{},"status":"failed"})
            print(f"[school:failed] {done}/{len(schools)} {school.get('name','')} ({sid}) error={exc}",flush=True)
    with ThreadPoolExecutor(max_workers=NETWORK_WORKERS) as network_pool:
        NETWORK_POOL = network_pool
        school_workers = min(len(schools), 5 if COLLECTION_TEST_MODE else 2)
        print(f"[pipeline] schoolWorkers={school_workers} testMode={COLLECTION_TEST_MODE} downloadLimitPerSchool={min(MAX_IMAGE_DOWNLOADS_PER_SCHOOL, TEST_MAX_IMAGE_DOWNLOADS_PER_SCHOOL) if COLLECTION_TEST_MODE else MAX_IMAGE_DOWNLOADS_PER_SCHOOL}", flush=True)
        with ThreadPoolExecutor(max_workers=school_workers) as school_pool:
            futures=[school_pool.submit(safe_collect,school) for school in schools]
            for future in as_completed(futures):
                future.result()
                write_checkpoint()
                print(f"[checkpoint] persisted {len(diagnostics)}/{len(schools)} schools", flush=True)
        NETWORK_POOL = None
    write_checkpoint()
    print(f"Scanned {len(schools)} schools; {len(records)} have at least one licensed image.")
if __name__=="__main__": main()