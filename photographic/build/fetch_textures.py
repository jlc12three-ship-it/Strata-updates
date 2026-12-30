"""Download only the explicitly selected, redistributable 4K Poly Haven PBR maps."""
import concurrent.futures, hashlib, json, struct, urllib.request, urllib.parse, pathlib, sys, time
ROOT=pathlib.Path(__file__).resolve().parents[1]
DEST=ROOT/'textures'
DEST.mkdir(parents=True,exist_ok=True)
ASSETS={'PhotoWall':('concrete_wall_009','Charlotte Baglioni',1.8),
        'PhotoFloor':('smooth_concrete_floor','Dimitrios Savva',2.)}
MAPS={'Color':'diff','Normal':'nor_dx','ARM':'arm'}
UA={'User-Agent':'Strata-Development/0.2.11 (CC0 asset acquisition)'}
MAX=136*1024*1024
def get(url, limit):
    req=urllib.request.Request(url,headers=UA)
    for retry in range(3):
        try:
            with urllib.request.urlopen(req,timeout=80) as res:
                if urllib.parse.urlparse(res.geturl()).hostname not in ('dl.polyhaven.org','api.polyhaven.com','cdn.polyhaven.com'):
                    raise RuntimeError('Unexpected asset host')
                data=res.read(limit+1)
            if len(data)>limit:raise ValueError('Asset too large')
            return data
        except Exception:
            if retry==2:raise
            time.sleep(2**retry)
def meta(asset):
    try:return json.loads(get('https://api.polyhaven.com/files/'+asset,2*1024*1024))
    except Exception as e:
        print('Provider inventory unavailable:',asset, str(e),flush=True)
        return {}
def fetch(args):
    prefix,asset,artist,size,kind,key,inventory=args
    url=f'https://dl.polyhaven.org/file/ph-assets/Textures/png/4k/{asset}/{asset}_{key}_4k.png'
    rec=inventory.get(key,{}).get('4k',{}).get('png',{})
    if rec.get('url') and rec['url']!=url:raise RuntimeError('Provider URL differs from selected file')
    data=get(url,MAX)
    if rec.get('md5') and hashlib.md5(data).hexdigest()!=rec['md5'].lower():raise RuntimeError('Provider checksum mismatch')
    if rec.get('size') and len(data)!=int(rec['size']):raise RuntimeError('Provider length mismatch')
    if data[:8]!=b'\x89PNG\r\n\x1a\n' or data[12:16]!=b'IHDR':raise RuntimeError('Not a PNG')
    width,height=struct.unpack('>II',data[16:24])
    if max(width,height)!=4096 or min(width,height)<2048:raise RuntimeError(f'Unexpected resolution {width}x{height}')
    name=prefix+kind+'.png'
    (DEST/name).write_bytes(data)
    print(name,width,height,len(data),flush=True)
    return {'file':name,'source':url,'asset':asset,'artist':artist,'license':'CC0-1.0','source_page':'https://polyhaven.com/a/'+asset,'width_m':size,'size':len(data),'width':width,'height':height,'sha256':hashlib.sha256(data).hexdigest(),'provider_md5':rec.get('md5')}
def main():
    inventory={a:meta(a) for a,_,_ in ASSETS.values()}
    jobs=[(prefix,a,artist,size,k,key,inventory[a]) for prefix,(a,artist,size) in ASSETS.items() for k,key in MAPS.items()]
    with concurrent.futures.ThreadPoolExecutor(max_workers=3) as pool:result=list(pool.map(fetch,jobs))
    (DEST/'ASSET-SOURCES.json').write_text(json.dumps({'license_url':'https://polyhaven.com/license','maps':result},indent=2))
if __name__=='__main__':main()
