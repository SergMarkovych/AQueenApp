import json,os,sys,hashlib,shutil,collections
sp=sys.argv[1]; root='D:/Git/AQueenApp'
SKIP={'bin','obj','.git','.vs','tests','TestResults'}
def files(d):
    out={}
    for dp,dn,fn in os.walk(d):
        dn[:]=[x for x in dn if x not in SKIP]
        for f in fn:
            if f.endswith(('.cs','.csproj')):
                p=os.path.join(dp,f)
                out[os.path.relpath(p,d).replace(os.sep,'/')]=open(p,encoding='utf-8-sig',errors='replace').read()
    return out
H=lambda s: hashlib.sha256(s.encode()).hexdigest().upper()
man=[json.loads(l) for l in open(sp+'/heldout-manifest.jsonl',encoding='utf-8-sig')]
outm=[]; stats=collections.Counter()
for m in man:
    before=files(f"{root}/tests/Fixtures/{m['fixture']}"); after=files(m['sandbox'])
    ents=[]
    for p in sorted(set(before)|set(after)):
        b,a=before.get(p),after.get(p)
        if b==a: continue
        st=0 if b is None else (2 if a is None else 1)
        ents.append({'path':p,'status':st,'beforeHash':H(b or ''),'afterHash':H(a or ''),'beforeContent':b or '','afterContent':a or ''})
    stats['nonempty' if ents else 'empty']+=1
    rd=f"{sp}/heldout-runs/{m['runId']}"; os.makedirs(rd,exist_ok=True)
    for f in ('contract.json','ledger.jsonl','outcome.json'): shutil.copy(f"{m['runDir']}/{f}",rd)
    json.dump({'runId':m['runId'],'entries':ents,'truncated':False},open(rd+'/diff.json','w',encoding='utf-8'))
    m['runDir']=rd; outm.append(m)
open(sp+'/heldout-rebuilt-manifest.jsonl','w',encoding='utf-8').write(''.join(json.dumps(m)+'\n' for m in outm))
print(stats, collections.Counter(m['label'] for m in outm))
