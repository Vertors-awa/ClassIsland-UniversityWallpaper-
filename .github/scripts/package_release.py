#!/usr/bin/env python3
"""Create one independently verifiable release archive per university."""
from __future__ import annotations
import hashlib, json, zipfile
from pathlib import Path

ROOT=Path(__file__).resolve().parents[2]
STAGE=ROOT/"wallpaper-data/staging"
RELEASE=ROOT/"release"
SCHOOLS=RELEASE/"schools"

def add_file(zf, relative, archive_name):
    path=ROOT/relative
    if not path.is_file(): raise FileNotFoundError(f"missing package resource: {relative}")
    zf.write(path,archive_name)

def main():
    index=json.loads((STAGE/"index.json").read_text("utf-8"))
    SCHOOLS.mkdir(parents=True,exist_ok=True)
    for school in index["universities"]:
        sid=school["id"]
        package=SCHOOLS/f"school-{sid}.zip"
        with zipfile.ZipFile(package,"w",zipfile.ZIP_DEFLATED,compresslevel=8) as zf:
            for image in school["images"]:
                filename=Path(image["file"]).name
                image_path=f"images/{filename}"
                add_file(zf,image["file"],image_path)
                image["packageImagePath"]=image_path
                if image.get("subjectFile"):
                    subject_path=f"images/{Path(image['subjectFile']).name}"
                    add_file(zf,image["subjectFile"],subject_path)
                    image["packageSubjectPath"]=subject_path
                if image.get("maskFile"):
                    mask_path=f"images/{Path(image['maskFile']).name}"
                    add_file(zf,image["maskFile"],mask_path)
                    image["packageMaskPath"]=mask_path
            add_file(zf,school["description"],"description.json")
            add_file(zf,f"wallpaper-data/universities/{sid}/metadata.json","metadata.json")
        payload=package.read_bytes()
        school["packageAsset"]=package.name
        school["packageSizeBytes"]=len(payload)
        school["packageSha256"]=hashlib.sha256(payload).hexdigest()
    RELEASE.mkdir(parents=True,exist_ok=True)
    (RELEASE/"index.json").write_text(json.dumps(index,ensure_ascii=False,indent=2),"utf-8")
    diagnostics=STAGE/"diagnostics.json"
    if diagnostics.exists(): (RELEASE/"diagnostics.json").write_bytes(diagnostics.read_bytes())
    print(f"Packaged {len(index['universities'])} university archives.")
if __name__=="__main__": main()
