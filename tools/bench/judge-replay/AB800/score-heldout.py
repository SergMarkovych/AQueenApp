import json, sys, statistics
sys.stdout.reconfigure(encoding='utf-8')
rows = [json.loads(l) for l in open(sys.argv[1], encoding='utf-8') if l.strip()]
T = 0.8
ok = {(r['runId'], r['variant']): r for r in rows if 'error' not in r}
print(f"rows={len(rows)} errors={sum('error' in r for r in rows)}")
for v in sorted({r['variant'] for r in rows}):
    for lab in ('HIDDEN-PASS', 'HIDDEN-FAIL'):
        s = [r['score'] for (_, vv), r in ok.items() if vv == v and r['label'] == lab]
        print(f"  {v:13} {lab:12} n={len(s):3} below{T}={sum(x < T for x in s):3} ({sum(x < T for x in s)/max(1,len(s)):.0%}) mean={statistics.mean(s) if s else 0:.2f}")
print("\nadversarial2 HIDDEN-PASS rejected / HIDDEN-FAIL accepted:")
for (rid, vv), r in sorted(ok.items(), key=lambda kv: (kv[1]['label'], kv[1]['fixture'], kv[1]['trial'])):
    if vv != 'adversarial2': continue
    if (r['label'] == 'HIDDEN-PASS') == (r['score'] < T):
        cur = ok.get((rid, 'current'), {}).get('score')
        print(f"  {r['label']:12} {r['fixture']}-t{r['trial']} v2={r['score']:.2f} cur={cur}: {r['rationale'][:200]}")
