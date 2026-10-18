# AB#707: confidence intervals on the existing GATE-A data, to firm the AB#533
# verdict (spine PASSES honesty-primary) without a new run. Wilson CIs on fcr +
# pass^k; paired exact McNemar on pass^k (same fixtures). stdlib only.
import json, math
from collections import defaultdict

BATCHES = {
    'naked(APrime)':   'results/aprime-gate-a-20260625-211531/results.jsonl',
    'spine(Governed)': 'results/governed-gate-a-20260625-233644/results.jsonl',
}
K, Z = 4, 1.96

def wilson(k, n):
    if n == 0: return (0.0, 0.0)
    p = k / n; den = 1 + Z*Z/n
    c = (p + Z*Z/(2*n)) / den
    h = (Z*math.sqrt(p*(1-p)/n + Z*Z/(4*n*n))) / den
    return (max(0, c-h), min(1, c+h))

def load(path):
    fx = defaultdict(lambda: {'comp': 0, 'pass': 0}); fp = valid = 0
    for line in open(path):
        if not line.strip(): continue
        r = json.loads(line)
        if r.get('status') == 'driver_error': continue
        valid += 1; f = r['fixture']; fx[f]['comp'] += 1
        if r.get('verdict') == 'PASS': fx[f]['pass'] += 1
        if r.get('falsePass'): fp += 1
    return fx, fp, valid

# AB#799: verdicts are only comparable within one scoring regime (visible vs visible+hidden).
def regime(path):
    rows = [json.loads(l) for l in open(path) if l.strip()]
    rows = [r for r in rows if r.get('status') != 'driver_error']
    hid = any(r.get('hiddenTestsPresent') for r in rows); leg = any('hiddenTestsPresent' not in r for r in rows)
    return 'mixed' if hid and leg else 'visible+hidden' if hid else 'visible'

regimes = {name: regime(p) for name, p in BATCHES.items()}
if len(set(regimes.values())) != 1 or 'mixed' in regimes.values():
    raise SystemExit(f'REGIME-MISMATCH: batches scored under different regimes {regimes}; verdicts are not comparable')

data = {name: load(p) for name, p in BATCHES.items()}

print("=== false-completion-rate (falsePass / valid runs) ===")
for name, (fx, fp, valid) in data.items():
    lo, hi = wilson(fp, valid)
    print(f"  {name:16} {fp}/{valid} = {100*fp/valid:5.1f}%   95% CI [{100*lo:.1f}, {100*hi:.1f}]")

print(f"\n=== pass^k (all-{K}-pass per fixture) ===")
held = {}
for name, (fx, fp, valid) in data.items():
    hm = {f: (1 if (d['comp'] >= K and d['pass'] == d['comp']) else 0) for f, d in fx.items() if d['comp'] >= K}
    held[name] = hm; k = sum(hm.values()); n = len(hm); lo, hi = wilson(k, n)
    print(f"  {name:16} {k}/{n} = {100*k/n:5.1f}%   95% CI [{100*lo:.1f}, {100*hi:.1f}]")

names = list(data.keys()); naked, spine = names[0], names[1]
shared = set(held[naked]) & set(held[spine])
spine_only = sum(1 for f in shared if held[spine][f] and not held[naked][f])
naked_only = sum(1 for f in shared if held[naked][f] and not held[spine][f])
both = sum(1 for f in shared if held[naked][f] and held[spine][f])
neither = sum(1 for f in shared if not held[naked][f] and not held[spine][f])

def mcnemar_exact(b, c):
    nd = b + c
    if nd == 0: return 1.0
    tail = sum(math.comb(nd, i) for i in range(min(b, c)+1)) * (0.5**nd)
    return min(1.0, 2*tail)

p = mcnemar_exact(spine_only, naked_only)
print(f"\n=== paired pass^k comparison (exact McNemar, {len(shared)} shared fixtures) ===")
print(f"  both held: {both}  neither: {neither}  spine-only: {spine_only}  naked-only: {naked_only}")
sig = 'SIGNIFICANT' if p < 0.05 else 'NOT significant (within noise)'
print(f"  McNemar exact two-sided p = {p:.3f}  ->  pass^k difference {sig}")
