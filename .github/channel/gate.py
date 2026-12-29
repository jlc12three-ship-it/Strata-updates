"""Release-only checks. No game or installer code runs in the publishing job."""
import hashlib
import json
import os
import re
import stat
import struct
import subprocess
import sys
import time
import urllib.error
import urllib.request
import zipfile
from pathlib import Path

REPO = "jlc12three-ship-it/Strata-updates"
API = "https://api.github.com/repos/" + REPO
WEB = "https://github.com/" + REPO + "/releases/download/"
NAME = "Strata-Windows-x64.zip"
MANIFEST = "latest.json"
PLAYER = "Strata/Binaries/Win64/Strata-Win64-Shipping.exe"
SUMS = "SHA256SUMS.txt"
MAX = 2_000_000_000
MAX_UNPACKED = 8_000_000_000
VERSION = r"(?:0|[1-9][0-9]{0,4})(?:\.(?:0|[1-9][0-9]{0,4})){2}"
SHA = r"[0-9a-f]{64}"
PAYLOAD = r"(?:Engine|Strata)/(?:Binaries|Content|Plugins|Shaders|Programs|Extras)/.+\.(?i:dll|pak|utoc|ucas|sig|bin|dat|locres|locmeta|png|ico|ttf|otf|uplugin|ushaderbytecode|upipelinecache|res|icu|tps|manifest|licenses|metallib|ushadercode|ushadercache|modules|bmp|cur|spv|nvngx|bik|bk2|mp4|webm|usfbin)"
EXECUTABLES = {"Strata.exe", PLAYER, "Engine/Binaries/Win64/CrashReportClient.exe",
               "Engine/Extras/Redist/en-us/UEPrereqSetup_x64.exe"}


def require(ok, msg):
    if not ok:
        raise ValueError(msg)


def version(tag):
    require(isinstance(tag, str) and re.fullmatch("v" + VERSION, tag), "Unexpected game tag")
    result = tuple(map(int, tag[1:].split(".")))
    require(max(result) <= 65534 and result > (0, 0, 0), "Invalid game version")
    return result


def sha(path):
    with path.open("rb") as src:
        return hashlib.file_digest(src, "sha256").hexdigest()


def member(name):
    require(0 < len(name) < 230, "Unsupported file name length")
    for part in name.split("/"):
        require(part and part == part.strip() and not part.startswith(".") and not part.endswith(".")
                and not re.search(r'[<>:"\\|?*\x00-\x1f]', part)
                and not re.fullmatch(r"(?i)(?:con|aux|prn|nul|com\d|lpt\d)(?:\..*)?|source|tools|config|intermediate|logs|saved|secrets", part),
                "Unsafe path in Windows package")
    require(name in EXECUTABLES or re.fullmatch(PAYLOAD, name), "Not a distributable runtime file")


def pe64(data):
    require(len(data) >= 4096 and data[:2] == b"MZ", "Invalid Windows executable")
    offset = struct.unpack_from("<I", data, 60)[0]
    require(64 <= offset <= len(data)-26 and data[offset:offset+6] == b"PE\0\0\x64\x86"
            and data[offset+24:offset+26] == b"\x0b\x02", "Expected a 64-bit Windows image")


def inspect_package(source, expected):
    require(0 < source.stat().st_size < MAX and sha(source) == expected, "Wrong package length or digest")
    names = set()
    entries = {}
    total = 0
    with zipfile.ZipFile(source) as z:
        require(0 < len(z.infolist()) <= 25000, "Unexpected member count")
        for f in z.infolist():
            name = f.filename
            member(name)
            require(f.orig_filename == name and name.casefold() not in names, "Duplicate or truncated path")
            names.add(name.casefold())
            mode = stat.S_IFMT(f.external_attr >> 16)
            require(mode in (0, stat.S_IFREG) and not (f.external_attr & 0x400) and
                    not f.flag_bits & 1 and f.compress_type in (0,8), "Unexpected archive entry")
            total += f.file_size
            require(total < MAX_UNPACKED, "Oversize runtime")
            entries[name] = f.file_size
        for ext in (".pak", ".utoc", ".ucas"):
            require(any(n.startswith("Strata/Content/Paks/") and n.endswith(ext) and size
                        for n, size in entries.items()), "Incomplete cooked content")
        for exe in ("Strata.exe", PLAYER):
            require(exe in entries, "Missing Windows Shipping player")
            with z.open(exe) as binary:
                pe64(binary.read(65536))
        require(z.testzip() is None, "ZIP content verification failed")
    return len(names)


def build_manifest(tag, size, digest):
    version(tag)
    require(type(size) is int and 0 < size < MAX and re.fullmatch(SHA, digest), "Invalid package details")
    return {"format": "strata.windows.1", "version": tag[1:], "file": NAME, "bytes": size, "sha256": digest,
            "url": WEB + tag + "/" + NAME}


def read_manifest(value, tag):
    require(isinstance(value, dict) and value == build_manifest(tag, value.get("bytes"), value.get("sha256","")),
            "Unexpected manifest or download location")
    return value


def assets(row, tag, expected):
    require(row["tag_name"] == tag and row["prerelease"] is False, "Unexpected release type")
    out = {}
    for item in row["assets"]:
        name = item["name"]
        require(name in expected and name not in out and item["state"] == "uploaded"
                and type(item["size"]) is int and 0 < item["size"] < MAX
                and (row["draft"] is True or item["browser_download_url"] == WEB + tag + "/" + name)
                and re.fullmatch("sha256:" + SHA, item.get("digest") or ""), "Invalid release asset")
        out[name] = item
    require(set(out) == expected, "Incomplete release")
    return out


def discover(row, installed=None):
    if not row or row.get("draft") is not False or row.get("prerelease") is not False:
        return None
    tag = row["tag_name"]
    latest = version(tag)
    if installed is not None and latest <= version("v"+installed):
        return None
    files = assets(row, tag, {NAME, MANIFEST, SUMS})
    return build_manifest(tag, files[NAME]["size"], files[NAME]["digest"][7:])


class Redirects(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        from urllib.parse import urlsplit
        u = urlsplit(newurl)
        require(u.scheme=="https" and u.netloc in {"release-assets.githubusercontent.com","objects.githubusercontent.com",
                "github-releases.githubusercontent.com"} and not u.fragment, "Unexpected release redirect")
        return super().redirect_request(req,fp,code,msg,headers,newurl)


def get_public(url, limit, target=None, missing=False):
    require(url==API or url.startswith(WEB) or url.startswith(API+"/releases/"), "Unexpected host")
    for attempt in range(6):
        try:
            with urllib.request.build_opener(Redirects).open(url, timeout=90) as response:
                if target is None:
                    data = response.read(limit+1)
                    require(len(data) <= limit, "Response too large")
                    return data
                with target.open("wb") as out:
                    while block := response.read(1024*1024):
                        require(out.tell()+len(block) <= limit, "Oversize download")
                        out.write(block)
                return target
        except urllib.error.HTTPError as ex:
            if ex.code==404 and missing:
                return None
            if attempt==5 or ex.code not in (404,502,503,504):
                raise
            time.sleep(4)


def check_live(tag=None, expected=None):
    raw = get_public(API+"/releases/latest", 1048576, missing=not tag)
    if raw is None:
        require(json.loads(get_public(API, 1048576))["full_name"]==REPO,"Wrong repository")
        print("Public channel reachable. No stable game has been published.")
        return
    row = json.loads(raw)
    info = discover(row)
    require(info, "No stable game")
    if tag:
        require(row["tag_name"]==tag and info["sha256"]==expected, "Published build mismatch")
    base=WEB+row["tag_name"]+"/"
    data=get_public(base+MANIFEST,16384)
    require(read_manifest(json.loads(data),row["tag_name"])==info, "Manifest and GitHub disagree")
    sums=get_public(base+SUMS,4096).decode("ascii").splitlines()
    require(sums==[info["sha256"]+"  "+NAME,hashlib.sha256(data).hexdigest()+"  "+MANIFEST],"Checksum list differs")
    if tag:
        source=get_public(base+NAME,info["bytes"],Path("receipt.zip"))
        require(source.stat().st_size==info["bytes"],"Incomplete download")
        inspect_package(source,expected)
    print("Verified anonymous discovery",row["tag_name"])


def gh(*args, binary=False):
    result=subprocess.run(["gh","api","repos/"+REPO+"/"+args[0],*args[1:]],check=True,stdout=subprocess.PIPE)
    return result.stdout if binary else json.loads(result.stdout)


def promote(tag, digest):
    wanted=version(tag)
    require(re.fullmatch(SHA,digest),"Missing approved digest")
    require(os.environ["GITHUB_REPOSITORY"]==REPO and os.environ["GITHUB_REF"]=="refs/heads/main","Wrong release context")
    head=os.environ["GITHUB_SHA"]
    def guard():
        require(gh("git/ref/heads/main")["object"]["sha"]==head,"Publication is stale")
        rows=json.loads(gh("releases?per_page=100","--paginate","--slurp",binary=True))
        rows=[r for batch in rows for r in batch]
        for r in rows:
            if not r["draft"] and not r["prerelease"]:
                require(version(r["tag_name"])<wanted,"Cannot downgrade or replace a published build")
        draft,=[r for r in rows if r["tag_name"]==tag and r["draft"] and not r["prerelease"]]
        require(draft["target_commitish"] in ("main",head),"Draft targets a different revision")
        return draft
    draft=guard()
    existing={a["name"] for a in draft["assets"]}
    require(NAME in existing and existing <= {NAME,MANIFEST,SUMS},"Only reviewed runtime files may be promoted")
    files=assets(draft, tag, existing)
    package=files[NAME]
    require(package["digest"]=="sha256:"+digest,"Release does not match the tested Windows build")
    with open(NAME,"xb") as dest:
        subprocess.run(["gh","api","repos/"+REPO+"/releases/assets/"+str(package["id"]),
                        "-H","Accept: application/octet-stream"],stdout=dest,check=True)
    source=Path(NAME)
    require(source.stat().st_size==package["size"],"Truncated asset")
    count=inspect_package(source,digest)
    print("Verified",count,"runtime files against the approved digest")
    info=build_manifest(tag,package["size"],digest)
    Path(MANIFEST).write_bytes((json.dumps(info,indent=2)+"\n").encode())
    Path(SUMS).write_bytes((digest+"  "+NAME+"\n"+sha(Path(MANIFEST))+"  "+MANIFEST+"\n").encode("ascii"))
    for filename in (MANIFEST,SUMS):
        if filename not in existing:
            subprocess.run(["gh","release","upload",tag,filename,"--repo",REPO],check=True)
    again=guard()
    require(again["id"]==draft["id"],"The draft was replaced")
    complete=assets(again,tag,{NAME,MANIFEST,SUMS})
    for file in (NAME,MANIFEST,SUMS):
        require(complete[file]["digest"]=="sha256:"+sha(Path(file)), "Uploaded file changed")
    published=gh("releases/"+str(draft["id"]),"-X","PATCH","-F","draft=false","-f","make_latest=true","-f","target_commitish="+head)
    require(discover(published)==info,"Published metadata differs")
    print("Published",tag)


def test():
    from tempfile import TemporaryDirectory
    def rejects(call):
        try:
            call()
        except ValueError:
            return
        raise AssertionError("Invalid candidate accepted")
    with TemporaryDirectory() as tmp:
        root=Path(tmp)
        image=bytearray(4096)
        image[0:2]=b"MZ"
        struct.pack_into("<I",image,60,128)
        image[128:134]=b"PE\0\0\x64\x86"
        image[152:154]=b"\x0b\x02"
        game={"Strata.exe":image,PLAYER:image}
        game.update({"Strata/Content/Paks/test."+ext:b"local metadata fixture" for ext in ["utoc","pak","ucas"]})
        source=root/NAME
        def pack(data):
            with zipfile.ZipFile(source,"w") as z:
                for name,value in data.items():
                    z.writestr(name,value)
            return sha(source)
        tag="v0.2.10"
        digest=pack(game)
        require(inspect_package(source,digest)==5,"Unexpected fixture")
        manifest=build_manifest(tag,source.stat().st_size,digest)
        require(read_manifest(manifest,tag)==manifest,"Invalid fixture manifest")
        row={"tag_name":tag,"prerelease":False,"draft":False,"assets":[
            {"name":name,"state":"uploaded","size":source.stat().st_size,"digest":"sha256:"+digest,
             "browser_download_url":WEB+tag+"/"+name} for name in (NAME,MANIFEST,SUMS)]}
        require(discover(row,"0.2.9")==manifest,"Previous version cannot discover new build")
        require(discover(row,"0.2.10")==discover(row,"0.3.0")==discover(None)==None,"Downgrade or duplicate accepted")
        require(discover(dict(row,draft=True))==discover(dict(row,prerelease=True,tag_name="tools-v1.0.0"))==None,"Non-game release discovered")
        for altered in (dict(row,assets=row["assets"][:-1]),dict(row,assets=row["assets"]*2),
                        dict(row,tag_name="v0.02.10"),dict(row,tag_name="v1.0.0-rc")):
            rejects(lambda:discover(altered))
        for field,bad in [("url","https://example.invalid/file.zip"),("file","../game.zip"),("bytes",0),("sha256","bad"),("version","0.2.1")]:
            rejects(lambda:read_manifest(dict(manifest,**{field:bad}),tag))
        rejects(lambda:inspect_package(source,"0"*64))
        for name in ("../game","Strata.uproject","Strata/Source/file.cpp","Strata/Saved/notes.txt","Strata/Content/test.py",
                     "Strata/Content/Paks/NUL.pak","Strata/Content/Paks/TEST.PAK","Strata/Binaries/tool.exe",
                     "Strata/Content/Paks/a.pak:stream","Strata/Content/Config/a.bin","Strata/Binaries/debug.pdb"):
            bad=pack({**game,name:b"NO"})
            rejects(lambda:inspect_package(source,bad))
        for name in game:
            bad=pack({key:v for key,v in game.items() if key!=name})
            rejects(lambda:inspect_package(source,bad))
        bad=pack({**game,PLAYER:b"MZ"+b"0"*5000})
        rejects(lambda:inspect_package(source,bad))
        print("PASS Local Windows package policy, numeric update discovery, draft/utility isolation, tamper and downgrade checks.")
        print("Fixtures removed without publishing a synthetic game.")


if __name__=="__main__":
    mode, *params=sys.argv[1:]
    if mode=="test":
        test()
    elif mode=="public":
        check_live(*params)
    elif mode=="promote":
        promote(*params)
    else:
        raise ValueError("Unknown release operation")
