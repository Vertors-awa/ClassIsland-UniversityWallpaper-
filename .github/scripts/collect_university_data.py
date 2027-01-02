#!/usr/bin/env python3
"""Collect public university photo metadata and separately licensed campus photos."""
from __future__ import annotations
import argparse, hashlib, json, os, re, time, shutil
from concurrent.futures import ThreadPoolExecutor, as_completed
from pathlib import Path
from urllib.parse import quote, urljoin, urlparse
import requests
from bs4 import BeautifulSoup
from PIL import Image
from io import BytesIO

ROOT = Path(__file__).resolve().parents[2]
DATA = ROOT / "wallpaper-data"
BLOCK = re.compile(r"二维码|校徽|校标|logo|emblem|crest|poster|海报|招生宣传|宣传册|宣传图|截图|screenshot|banner|广告|招生简章|宣传片", re.I)
CAMPUS = re.compile(r"校园|校区|校园风光|校园景观|教学楼|图书馆|操场|宿舍|campus|university|college|building|library", re.I)
LICENSES = {"CC0", "CC0 1.0", "CC BY 4.0", "CC BY 3.0", "CC BY 2.0", "CC BY-SA 4.0", "CC BY-SA 3.0", "CC BY-SA 2.0", "Public domain"}
HEADERS = {"User-Agent": "ClassIsland-UniversityWallpaper/1.0 (GitHub Actions data collection)"}

def get(url, timeout=20):
    r = requests.get(url, headers=HEADERS, timeout=timeout, allow_redirects=True)
    r.raise_for_status()
    if urlparse(r.url).scheme != "https":
        raise ValueError("redirected to non-HTTPS URL")
    return r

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

def text_sources(school):
    result = {"name": school["name"], "province": school.get("province") or "", "city": school.get("location") or "",
              "concise": "", "full": school.get("fallbackDescription") or "", "sources": [], "translation_pending": True}
    urls = []
    if school.get("officialHomepage"): urls.append(school["officialHomepage"])
    for url in urls:
        try:
            soup = BeautifulSoup(get(url).text, "html.parser")
            meta = soup.find("meta", attrs={"name": re.compile("description", re.I)}) or soup.find("meta", attrs={"property": "og:description"})
            if meta and meta.get("content"):
                result["full"] = meta["content"].strip()
                result["sources"].append({"type":"official-homepage","url":url,"fetchedAt":int(time.time())})
                break
        except Exception as e:
            result["sources"].append({"type":"official-homepage","url":url,"error":str(e)[:240]})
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
    for page in dict.fromkeys(urls):
        try:
            soup = BeautifulSoup(get(page).text, "html.parser")
            for img in soup.find_all("img"):
                src = img.get("data-src") or img.get("src") or img.get("data-original")
                if not src: continue
                title = " ".join([img.get("alt",""), img.get("title",""), Path(urlparse(src).path).name])
                if BLOCK.search(title): continue
                found.append({"title":title or school["name"]+" 校园图片","url":urljoin(page,src),"page":page,
                              "license":"undocumented","redistributable":False,"sourceType":"official-site"})
        except Exception:
            continue
    return found

def commons_candidates(school):
    query = f'"{school["name"]}" campus'
    api = "https://commons.wikimedia.org/w/api.php"
    params = {"action":"query","format":"json","generator":"search","gsrsearch":query,"gsrnamespace":6,
              "gsrlimit":30,"prop":"imageinfo","iiprop":"url|extmetadata","iiurlwidth":2400}
    try:
        data = get(api + "?" + requests.compat.urlencode(params)).json()
    except Exception:
        return []
    out=[]
    for page in (data.get("query",{}).get("pages",{}) or {}).values():
        info=(page.get("imageinfo") or [{}])[0]; meta=info.get("extmetadata",{})
        title=page.get("title","")
        if BLOCK.search(title) or not CAMPUS.search(title): continue
        license_name=meta.get("LicenseShortName",{}).get("value","")
        artist=BeautifulSoup(meta.get("Artist",{}).get("value",""),"html.parser").get_text(" ",strip=True)
        if license_name not in LICENSES: continue
        if license_name.startswith(("CC-BY","CC-BY-SA")) and not artist: continue
        out.append({"title":title,"url":info.get("thumburl") or info.get("url"),"page":info.get("descriptionurl"),
                    "license":license_name,"licenseUrl":meta.get("LicenseUrl",{}).get("value",""),"artist":artist,"redistributable":True,"sourceType":"wikimedia-commons"})
    return out

def inspect_download(candidate, school, dest):
    if not candidate.get("redistributable"): return None
    url=candidate.get("url","")
    if not url.startswith("https://") or BLOCK.search(url): return None
    try:
        raw=get(url, timeout=30).content
        if len(raw)>20*1024*1024: return None
        image=Image.open(BytesIO(raw)); image.verify()
        image=Image.open(BytesIO(raw)).convert("RGB")
        w,h=image.size
        if w<320 or h<180: return None
        # QR detection is an additional hard rejection when OpenCV is available.
        try:
            import cv2, numpy as np
            detector=cv2.QRCodeDetector()
            if detector.detect(np.array(image))[0]: return None
        except ImportError: pass
        digest=hashlib.sha256(raw).hexdigest()
        path=dest/(digest+".jpg"); image.save(path,"JPEG",quality=92,optimize=True)
        candidate.update({"id":digest[:20],"file":str(path.relative_to(ROOT)).replace("\\","/"),
                          "sha256":digest,"bytes":path.stat().st_size,"width":w,"height":h})
        return candidate
    except Exception:
        return None

def main():
    ap=argparse.ArgumentParser(); ap.add_argument("--previous-dir"); args=ap.parse_args()
    schools=load_schools(); stage=DATA/"staging"; stage.mkdir(parents=True,exist_ok=True)
    previous={}
    previous_root=Path(args.previous_dir) if args.previous_dir else None
    if args.previous_dir:
        p=Path(args.previous_dir)/"index.json"
        if p.exists():
            try: previous={x["id"]:x for x in json.loads(p.read_text("utf-8")).get("universities",[])}
            except Exception: pass
    diagnostics=[]; records=[]
    def collect(s):
        sid=s["id"]; out=DATA/"universities"/sid; images=out/"images"; images.mkdir(parents=True,exist_ok=True)
        text=text_sources(s)
        candidates=official_candidates(s)+commons_candidates(s)
        old=previous.get(sid,{})
        old_images=old.get("images",[])
        selected={}
        for old_item in old_images:
            if not old_item.get("redistributable"): continue
            old_file = (previous_root / old_item.get("file","")) if previous_root else None
            if old_file and old_file.is_file():
                local_file = images / old_file.name
                local_file.parent.mkdir(parents=True,exist_ok=True)
                if not local_file.exists(): shutil.copy2(old_file,local_file)
                retained=dict(old_item)
                retained["file"]=str(local_file.relative_to(ROOT)).replace("\\","/")
                for key in ("subjectFile","maskFile"):
                    if retained.get(key):
                        old_sidecar=previous_root/retained[key]
                        if old_sidecar.is_file():
                            new_sidecar=images/old_sidecar.name
                            if not new_sidecar.exists(): shutil.copy2(old_sidecar,new_sidecar)
                            retained[key]=str(new_sidecar.relative_to(ROOT)).replace("\\","/")
                selected[retained["sha256"]]=retained
        with ThreadPoolExecutor(max_workers=6) as pool:
            futures=[pool.submit(inspect_download,c,s,images) for c in candidates]
            for f in as_completed(futures):
                item=f.result()
                if item: selected[item["sha256"]]=item
        gallery=sorted(selected.values(),key=lambda x:(x.get("sourceType")!="wikimedia-commons",-(x.get("width",0)*x.get("height",0))))[:10]
        # Keep unlicensed source references separate; never package their image bytes.
        personal=[x for x in candidates if not x.get("redistributable")][:100]
        text_path=out/"description.json"; text_path.write_text(json.dumps(text,ensure_ascii=False,indent=2),"utf-8")
        (out/"metadata.json").write_text(json.dumps({"id":sid,"name":s["name"],"projects":s.get("projects",[]),
            "personalUseCandidates":personal,"imageCount":len(gallery)},ensure_ascii=False,indent=2),"utf-8")
        diagnostics.append({"id":sid,"name":s["name"],"candidateCount":len(candidates),"qualifiedCount":len(gallery),
                            "textSources":text["sources"],"status":"ok" if gallery else "no-qualified-public-image"})
        if gallery:
            records.append({"id":sid,"name":s["name"],"province":s.get("province") or "", "location":s.get("location") or "",
                            "projects":s.get("projects",[]),"officialHomepage":s.get("officialHomepage") or "", "description":"wallpaper-data/universities/"+sid+"/description.json",
                            "images":gallery})
    with ThreadPoolExecutor(max_workers=4) as pool:
        list(pool.map(collect,schools))
    index={"schemaVersion":1,"generatedAt":int(time.time()),"universityCount":len(records),"universities":records}
    (stage/"index.json").write_text(json.dumps(index,ensure_ascii=False,indent=2),"utf-8")
    (stage/"diagnostics.json").write_text(json.dumps({"schoolsScanned":len(schools),"schoolsPublished":len(records),
        "schools":sorted(diagnostics,key=lambda x:x["id"])},ensure_ascii=False,indent=2),"utf-8")
    print(f"Scanned {len(schools)} schools; {len(records)} have at least one licensed image.")
if __name__=="__main__": main()
