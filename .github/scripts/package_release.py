#!/usr/bin/env python3
"""Create deterministic per-university release archives and upload only changed packages."""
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
    info=zipfile.ZipInfo(archive_name,date_time=(1980,1,1,0,0,0))
    info.compress_type=zipfile.ZIP_DEFLATED
    info.external_attr=0o644 << 16
    zf.writestr(info,path.read_bytes(),compress_type=zipfile.ZIP_DEFLATED,compresslevel=8)

def main():
    index=json.loads((STAGE/"index.json").read_text("utf-8"))
    special_catalog=index.pop("personalUseCatalog", [])
    special_index={
        "schemaVersion": 1,
        "generatedAt": index.get("generatedAt", 0),
        "description": "Special-source index only. Image files are fetched from their original HTTPS sources after explicit user consent; this index does not grant redistribution rights.",
        "universities": special_catalog,
    }
    previous_path=STAGE/"previous-index.json"
    previous={}
    if previous_path.exists():
        try: previous={x["id"]:x for x in json.loads(previous_path.read_text("utf-8")).get("universities",[])}
        except Exception: previous={}
    SCHOOLS.mkdir(parents=True,exist_ok=True)
    changed=[]
    for school in index["universities"]:
        sid=school["id"]
        package=SCHOOLS/f"school-{sid}.zip"
        with zipfile.ZipFile(package,"w") as zf:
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
        payload=package.read_bytes()
        digest=hashlib.sha256(payload).hexdigest()
        school["packageAsset"]=package.name
        school["packageSizeBytes"]=len(payload)
        school["packageSha256"]=digest
        old=previous.get(sid,{})
        if old.get("packageSha256") == digest and old.get("packageAsset") == package.name:
            package.unlink()
        else:
            changed.append(package.name)
    RELEASE.mkdir(parents=True,exist_ok=True)
    (RELEASE/"index.json").write_text(json.dumps(index,ensure_ascii=False,indent=2),"utf-8")
    (RELEASE/"special-index.json").write_text(json.dumps(special_index,ensure_ascii=False,indent=2),"utf-8")
    diagnostics=STAGE/"diagnostics.json"
    if diagnostics.exists(): (RELEASE/"diagnostics.json").write_bytes(diagnostics.read_bytes())
    (RELEASE/"changed-assets.txt").write_text("\n".join(changed)+("\n" if changed else ""),"utf-8")
    print(f"Packaged {len(index['universities'])} universities; {len(changed)} archives changed.")
if __name__=="__main__": main()
