"""Scores the C# detector (VTag.Inference.CpuYoloDetector via detector-harness) on the labelled
교통안전(Bbox) sample with the same matching rules as evaluate.py.
usage: python evaluate_cs.py <교통안전(Bbox) root> <model.onnx> <harness.exe> <out.json> [cols rows ...]"""
import json, os, sys, struct, subprocess, collections, time
import numpy as np

root, model, harness, out = sys.argv[1:5]
grids = [tuple(map(int, g.split("x"))) for g in (sys.argv[5:] or ["1x1"])]
sys.argv = [sys.argv[0], root, model, out]
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import evaluate as ev  # noqa: E402


def run(items, cols, rows):
    p = subprocess.Popen([harness, model, str(cols), str(rows)], stdin=subprocess.PIPE, stdout=subprocess.PIPE)
    stats = {k: collections.Counter() for k in ev.GROUPS}
    scored = {k: [] for k in ev.GROUPS}
    npos = collections.Counter()
    by = collections.defaultdict(collections.Counter)
    conf = collections.Counter()
    times = []
    for name, gts in items:
        img = ev.imread(os.path.join(ev.IMG_DIR, name))
        h, w = img.shape[:2]
        p.stdin.write(struct.pack("<ii", w, h) + np.ascontiguousarray(img).tobytes())
        p.stdin.flush()
        r = json.loads(p.stdout.readline())
        times.append(r["ms"])
        preds = [(s, c, (l, t, rr, b)) for s, c, l, t, rr, b in r["d"]]
        for k, (gg, gp) in ev.GROUPS.items():
            tp, fp, miss = ev.match(gts, preds, 0.30, gg, gp)
            stats[k]["tp"] += len(tp); stats[k]["fp"] += fp; stats[k]["fn"] += len(miss)
            sc, n = ev.ap_scores(gts, preds, gg, gp)
            scored[k] += sc; npos[k] += n
            if k == "vehicle":
                for i, c in tp:
                    by[ev.size_bucket(gts[i][0])]["tp"] += 1
                    conf[(gts[i][1], c)] += 1
                for i in miss:
                    by[ev.size_bucket(gts[i][0])]["fn"] += 1
    p.stdin.close(); p.wait()
    res = {}
    for k in ev.GROUPS:
        s = stats[k]
        pr = s["tp"] / max(s["tp"] + s["fp"], 1)
        rc = s["tp"] / max(s["tp"] + s["fn"], 1)
        res[k] = dict(tp=s["tp"], fp=s["fp"], fn=s["fn"], precision=round(pr, 3), recall=round(rc, 3),
                      f1=round(2 * pr * rc / max(pr + rc, 1e-9), 3), ap50=round(ev.ap(scored[k], npos[k]), 3))
    res["size_recall"] = {b: round(v["tp"] / max(v["tp"] + v["fn"], 1), 3) for b, v in sorted(by.items())}
    sweep = {}
    for t in (0.2, 0.25, 0.3, 0.4, 0.5):
        sw = [x for x in scored["vehicle"] if x[0] >= t]
        tp = sum(1 for _, v in sw if v)
        sweep[t] = dict(precision=round(tp / max(len(sw), 1), 3), recall=round(tp / npos["vehicle"], 3))
    res["vehicle_threshold_sweep"] = sweep
    res["vehicle_class_confusion"] = {f"{g}->{c}": n for (g, c), n in conf.most_common(8)}
    res["ms_per_image_median"] = round(float(np.median(times)), 1)
    return res


items = ev.load()
results = {}
for cols, rows in grids:
    t0 = time.time()
    results[f"{cols}x{rows}"] = run(items, cols, rows)
    print(f"{cols}x{rows}", json.dumps(results[f"{cols}x{rows}"]["vehicle"]), results[f"{cols}x{rows}"]["size_recall"],
          f"{time.time() - t0:.0f}s", flush=True)
json.dump(results, open(out, "w", encoding="utf-8"), ensure_ascii=False, indent=1)
