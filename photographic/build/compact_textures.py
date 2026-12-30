from pathlib import Path
import hashlib, json, zipfile
from PIL import Image
ROOT=Path("photographic")
source=ROOT/"original/Strata-Photographic-Textures-4K.zip"
output=ROOT/"compact/Strata-Photographic-Textures-4K-Runtime.zip"
output.parent.mkdir(parents=True,exist_ok=True)
def sha(p):return hashlib.sha256(p).hexdigest()
if hashlib.file_digest(source.open("rb"),"sha256").hexdigest()!="edb940dd8cd968eaa245aadcb608b80866442f0cf6fc8db856205b9e51760d12":raise ValueError("Original verified texture pack mismatch")
with zipfile.ZipFile(source) as zin, zipfile.ZipFile(output,"w",zipfile.ZIP_STORED) as zout:
    metadata=json.loads(zin.read("ASSET-SOURCES.json"))
    for record in metadata["maps"]:
        name=record["file"]
        assert name in {a+b+".png" for a in ("PhotoWall","PhotoFloor") for b in ("Color","Normal","ARM")}
        raw=zin.read(name)
        assert sha(raw)==record["sha256"]
        import io
        img=Image.open(io.BytesIO(raw))
        assert img.size==(4096,4096)
        # Unreal's BC5 normal maps and 8-bit color/mask formats use this runtime precision.
        # Do not downsample the 4K source or apply gamma conversion to normal/mask maps.
        img=img.convert("RGB")
        buf=io.BytesIO();img.save(buf,format="PNG",compress_level=6)
        converted=buf.getvalue()
        record["original_sha256"]=record["sha256"]
        record["original_size"]=record["size"]
        record["sha256"]=sha(converted);record["size"]=len(converted)
        record["runtime_format"]="4K 8-bit RGB PNG (no spatial downsampling)"
        zout.writestr(name,converted)
        print(name,len(converted),flush=True)
    payload=json.dumps(metadata,indent=2).encode()
    zout.writestr("ASSET-SOURCES.json",payload)
    (output.parent/"ASSET-SOURCES.json").write_bytes(payload)
with zipfile.ZipFile(output) as z:assert z.testzip() is None
digest=hashlib.file_digest(output.open("rb"),"sha256").hexdigest()
(output.parent/"SHA256SUMS.txt").write_text(digest+"  "+output.name+"\n")
print("RUNTIME_PACK_MANIFEST="+json.dumps({"archive_sha256":digest,"archive_size":output.stat().st_size,"manifest_sha256":sha(payload),"maps":metadata["maps"]},separators=(",",":")))
