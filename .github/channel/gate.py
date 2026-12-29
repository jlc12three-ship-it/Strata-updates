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
SETUP = "Strata-Setup.exe"
LAUNCHER = "launcher-tools-v1.0.0"
LAUNCHER_DIGEST = "61fe13ff335d5f5e68bb0a335cb527c141211c964cc9561f864fca5ac665e5f4"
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
    files = assets(row, tag, {NAME, MANIFEST, SUMS, SETUP})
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


def launcher_asset():
    row=json.loads(get_public(API+"/releases/tags/"+LAUNCHER,1048576))
    require(row["tag_name"]==LAUNCHER and row["draft"] is False and row["prerelease"] is True, "Expected the tested launcher candidate")
    setup,=[a for a in row["assets"] if a["name"]==SETUP]
    require(setup["state"]=="uploaded" and type(setup["size"]) is int and 4096<setup["size"]<16000000
            and setup.get("digest")=="sha256:"+LAUNCHER_DIGEST
            and setup["browser_download_url"]==WEB+LAUNCHER+"/"+SETUP,"Invalid launcher asset")
    return setup


def stage_launcher(destination):
    setup=launcher_asset()
    get_public(setup["browser_download_url"],setup["size"],destination)
    require(destination.stat().st_size==setup["size"] and sha(destination)==setup["digest"][7:], "The published launcher changed")
    with destination.open("rb") as f:
        require(f.read(2)==b"MZ","Expected a Windows setup")
    print("Verified the already-tested Windows Setup.exe",setup["digest"])
    return setup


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
    files=assets(row,row["tag_name"],{NAME, MANIFEST, SUMS, SETUP})
    require(sums==[info["sha256"]+"  "+NAME,hashlib.sha256(data).hexdigest()+"  "+MANIFEST,
                   files[SETUP]["digest"][7:]+"  "+SETUP],"Checksum list differs")
    if tag:
        source=get_public(base+NAME,info["bytes"],Path("receipt.zip"))
        require(source.stat().st_size==info["bytes"],"Incomplete download")
        inspect_package(source,expected)
        setup=get_public(base+SETUP,files[SETUP]["size"],Path("receipt-setup.exe"))
        require(setup.stat().st_size==files[SETUP]["size"] and sha(setup)==files[SETUP]["digest"][7:], "Setup receipt differs")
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
    require(NAME in existing and existing <= {NAME,MANIFEST,SUMS,SETUP},"Only reviewed runtime files may be promoted")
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
    setup=stage_launcher(Path(SETUP))
    Path(SUMS).write_bytes((digest+"  "+NAME+"\n"+sha(Path(MANIFEST))+"  "+MANIFEST+"\n"+setup["digest"][7:]+"  "+SETUP+"\n").encode("ascii"))
    for filename in (MANIFEST,SUMS,SETUP):
        if filename not in existing:
            subprocess.run(["gh","release","upload",tag,filename,"--repo",REPO],check=True)
    again=guard()
    require(again["id"]==draft["id"],"The draft was replaced")
    complete=assets(again,tag,{NAME,MANIFEST,SUMS,SETUP})
    for file in (NAME,MANIFEST,SUMS,SETUP):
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
             "browser_download_url":WEB+tag+"/"+name} for name in (NAME,MANIFEST,SUMS,SETUP)]}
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



def test_promotion():
    from unittest.mock import patch
    from tempfile import TemporaryDirectory
    original=os.getcwd()
    with TemporaryDirectory() as scratch:
        try:
            os.chdir(scratch)
            # The fixture is never published and never executed.
            image=bytearray(4096)
            image[:2]=b"MZ"
            struct.pack_into("<I",image,60,128)
            image[128:134]=b"PE\0\0\x64\x86"
            image[152:154]=b"\x0b\x02"
            with zipfile.ZipFile("fixture.zip","w") as zip:
                zip.writestr("Strata.exe",image)
                zip.writestr(PLAYER,image)
                for ext in (".pak",".ucas",".utoc"):
                    zip.writestr("Strata/Content/Paks/fixture"+ext,b"fixture")
            body=Path("fixture.zip").read_bytes()
            good=hashlib.sha256(body).hexdigest()
            tag="v0.2.10"
            head="a"*40
            setup_bytes=b"MZ"+bytes(4096)
            def metadata(name, data):
                return {"name":name,"state":"uploaded","id":len(data),"size":len(data),
                        "digest":"sha256:"+hashlib.sha256(data).hexdigest(),"browser_download_url":WEB+tag+"/"+name}
            draft={"id":17,"draft":True,"prerelease":False,"tag_name":tag,"target_commitish":"main",
                   "assets":[metadata(NAME,body)]}
            events=[]
            def fake_gh(resource,*args,binary=False):
                if resource=="git/ref/heads/main":
                    return {"object":{"sha":head}}
                if resource.startswith("releases?"):
                    return json.dumps([[draft]]).encode()
                if resource=="releases/17":
                    require("-X" in args and "draft=false" in args,"Unexpected write")
                    require({a["name"] for a in draft["assets"]}=={NAME,MANIFEST,SUMS,SETUP},"Publish before files")
                    draft["draft"]=False
                    events.append("publish")
                    return draft
                raise ValueError("Unexpected API in test")
            def fake_cli(cmd,stdout=None,check=True):
                require(cmd[0]=="gh" and check,"Unexpected process")
                if cmd[1]=="api":
                    stdout.write(body)
                    events.append("download")
                elif cmd[1:3]==["release","upload"]:
                    name=cmd[4]
                    draft["assets"].append(metadata(name,Path(name).read_bytes()))
                    events.append(name)
                else:
                    raise ValueError("Unexpected command")
            def fake_launcher(path):
                path.write_bytes(setup_bytes)
                return metadata(SETUP,setup_bytes)
            import __main__ as this
            with patch.dict(os.environ,{"GITHUB_REPOSITORY":REPO,"GITHUB_REF":"refs/heads/main","GITHUB_SHA":head}), \
                    patch.object(this,"gh",fake_gh), patch.object(subprocess,"run",fake_cli), \
                    patch.object(this,"stage_launcher",fake_launcher):
                try:
                    promote(tag,"0"*64)
                except ValueError:
                    require(not events and draft["draft"],"Incorrect digest altered the draft")
                else:
                    raise ValueError("Wrong digest accepted")
                promote(tag,good)
            require(events==["download",MANIFEST,SUMS,SETUP,"publish"],"Wrong order of release operations")
            require(discover(draft,"0.2.8")["sha256"]==good,"Installed client could not discover fixture release")
            require((hashlib.sha256(setup_bytes).hexdigest()+"  "+SETUP) in Path(SUMS).read_text(),"Installer missing from receipt")
            print("PASS Simulated draft verification, attachment of tested installer, atomic publish and discovery; no network writes.")
        finally:
            os.chdir(original)

if __name__=="__main__":
    mode, *params=sys.argv[1:]
    if mode=="test":
        test()
        test_promotion()
    elif mode=="public":
        check_live(*params)
    elif mode=="launcher":
        stage_launcher(Path("checked-setup.exe"))
    elif mode=="promote":
        promote(*params)
    else:
        raise ValueError("Unknown release operation")
