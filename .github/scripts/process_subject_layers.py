#!/usr/bin/env python3
"""Generate optional transparent subject layers and alpha masks for licensed images."""
from __future__ import annotations
import hashlib, json, os, shutil, sys
from pathlib import Path
from PIL import Image
from rembg import new_session, remove

root=Path.cwd(); stage=root/"wallpaper-data/staging"; index_path=stage/"index.json"
if not index_path.exists(): raise SystemExit("staging index.json is missing")
index=json.loads(index_path.read_text("utf-8"))
MODEL_VERSION="u2netp-rembg-2.0.67"
session=None
processed=0; reused=0; failed=[]
for school in index.get("universities",[]):
    for item in school.get("images",[]):
        source=root/item["file"]
        if not source.is_file(): failed.append(item["id"]+": source missing"); continue
        subject=source.with_name(source.stem+".subject.png")
        mask=source.with_name(source.stem+".mask.png")
        if (item.get("subjectModelVersion")==MODEL_VERSION and subject.is_file() and mask.is_file()
            and hashlib.sha256(subject.read_bytes()).hexdigest()==item.get("subjectSha256")
            and hashlib.sha256(mask.read_bytes()).hexdigest()==item.get("maskSha256")):
            reused+=1
            continue
        try:
            if session is None: session=new_session("u2netp", providers=["CPUExecutionProvider"])
            with Image.open(source) as image: rgba=remove(image.convert("RGB"),session=session,alpha_matting=False,post_process_mask=True).convert("RGBA")
            if rgba.size[0]<320 or rgba.size[1]<180: raise ValueError("invalid output dimensions")
            rgba.save(subject,optimize=True)
            rgba.getchannel("A").save(mask,optimize=True)
            item["subjectFile"]=str(subject.relative_to(root)).replace("\\","/")
            item["maskFile"]=str(mask.relative_to(root)).replace("\\","/")
            item["subjectSha256"]=hashlib.sha256(subject.read_bytes()).hexdigest()
            item["maskSha256"]=hashlib.sha256(mask.read_bytes()).hexdigest()
            item["subjectModelVersion"]=MODEL_VERSION
            processed+=1
        except Exception as exc: failed.append(item["id"]+": "+str(exc)[:200])
(stage/"index.json").write_text(json.dumps(index,ensure_ascii=False,indent=2),"utf-8")
(stage/"processing-report.json").write_text(json.dumps({"processed":processed,"reused":reused,"failed":failed},ensure_ascii=False,indent=2),"utf-8")
if processed+reused==0: raise SystemExit("No valid subject assets are available.")
print(f"Generated {processed} subject layers; reused {reused}; failures={len(failed)}")
