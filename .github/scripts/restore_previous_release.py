#!/usr/bin/env python3
"""Restore previous per-university release archives to the collector's stable-gallery cache."""
from __future__ import annotations
import json, shutil, sys, zipfile
from pathlib import Path

def main():
    source=Path(sys.argv[1]); target=Path(sys.argv[2]); target.mkdir(parents=True,exist_ok=True)
    index_path=source/"index.json"
    if not index_path.exists():
        print("No previous university data release found; starting a fresh gallery.")
        return
    index=json.loads(index_path.read_text("utf-8"))
    shutil.copy2(index_path,target/"index.json")
    for school in index.get("universities",[]):
        asset=source/(school.get("packageAsset") or f"school-{school['id']}.zip")
        if not asset.is_file(): continue
        destination=target/"wallpaper-data"/"universities"/school["id"]
        destination.mkdir(parents=True,exist_ok=True)
        with zipfile.ZipFile(asset) as archive:
            for entry in archive.infolist():
                if entry.is_dir(): continue
                name=Path(entry.filename)
                if name.is_absolute() or ".." in name.parts: raise ValueError("unsafe path in previous school archive")
                output=destination/name
                output.parent.mkdir(parents=True,exist_ok=True)
                with archive.open(entry) as src, output.open("wb") as dst: shutil.copyfileobj(src,dst)
        # Recreate collector's repository-relative image paths and preserve the exact hash keys.
        for image in school.get("images",[]):
            image["file"]=f"wallpaper-data/universities/{school['id']}/images/{Path(image.get('packageImagePath','')).name}"
            if image.get("packageSubjectPath"):
                image["subjectFile"]=f"wallpaper-data/universities/{school['id']}/images/{Path(image['packageSubjectPath']).name}"
            if image.get("packageMaskPath"):
                image["maskFile"]=f"wallpaper-data/universities/{school['id']}/images/{Path(image['packageMaskPath']).name}"
        desc=destination/"description.json"
        school["description"]=f"wallpaper-data/universities/{school['id']}/description.json"
    (target/"index.json").write_text(json.dumps(index,ensure_ascii=False,indent=2),"utf-8")
    print(f"Restored {len(index.get('universities',[]))} previous university entries.")
if __name__=="__main__": main()
