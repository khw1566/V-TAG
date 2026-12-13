"""Replicates VTag.Inference CpuYoloDetector (letterbox, RGB/255, max-class, score>=t, per-class NMS 0.45)
and evaluates it against the labelled 교통안전(Bbox) sample."""
import json, os, sys, time, random, collections
import numpy as np, cv2, onnxruntime as ort

ROOT = sys.argv[1]
MODEL = sys.argv[2]
OUT = sys.argv[3]
IMG_DIR = os.path.join(ROOT, "원천데이터", "삼정고가교", "BC1000801")
LBL = os.path.join(ROOT, "라벨링데이터", "1.라벨링데이터", "삼정고가교", "BC1000801", "삼정고가교_BC1000801.json")
W = H = 416
COCO = {0: "person", 1: "bicycle", 2: "car", 3: "motorcycle", 5: "bus", 7: "truck"}
GT = {1: "car", 2: "smallbus", 3: "bus", 4: "truck", 5: "trailer", 6: "twowheel", 7: "person", 8: "ignore"}
VEH_GT = {"car", "smallbus", "bus", "truck", "trailer"}
VEH_P = {"car", "bus", "truck"}


def load():
    d = json.loads(open(LBL, "rb").read().decode("utf-8"))
    have = set(os.listdir(IMG_DIR))
    ann = {a["image_id"]: a for a in d["annotations"]}
    items = []
    for im in d["images"]:
        name = im["file_name"].split("/")[-1]
        if name not in have:
            continue
        a = ann[im["id"]]
        boxes = [(b, GT[c]) for b, c in zip(a["bbox"], a["category_id"])]
        items.append((name, boxes))
    return items


def imread(p):
    return cv2.imdecode(np.fromfile(p, np.uint8), cv2.IMREAD_COLOR)


def clock(name):
    # 20201007_170000-200027_S_167476 -> start + frame/30 s
    date, rest = name.split("_", 1)
    hh, mm, ss = int(rest[0:2]), int(rest[2:4]), int(rest[4:6])
    frame = int(name.rsplit("_", 1)[1].split(".")[0])
    t = hh * 3600 + mm * 60 + ss + frame / 30.0
    return (t / 3600.0) % 24


def period(h):
    # October, Busan: sunrise ~06:25, sunset ~17:55
    if 7.0 <= h < 17.5:
        return "day"
    if 6.0 <= h < 7.0 or 17.5 <= h < 18.5:
        return "dusk"
    return "night"


def session(threads):
    so = ort.SessionOptions()
    so.intra_op_num_threads = threads
    so.execution_mode = ort.ExecutionMode.ORT_SEQUENTIAL
    return ort.InferenceSession(MODEL, so, providers=["CPUExecutionProvider"])


def preprocess(bgr):
    fh, fw = bgr.shape[:2]
    s = min(W / fw, H / fh)
    rw, rh = min(max(round(fw * s), 1), W), min(max(round(fh * s), 1), H)
    left, top = (W - rw) // 2, (H - rh) // 2
    rgb = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
    r = cv2.resize(rgb, (rw, rh), interpolation=cv2.INTER_LINEAR).astype(np.float32) / 255.0
    t = np.full((H, W, 3), 114 / 255.0, np.float32)
    t[top:top + rh, left:left + rw] = r
    return t.transpose(2, 0, 1)[None], (left, top, rw / fw, rh / fh)


def iou(a, b):
    ix = max(0, min(a[2], b[2]) - max(a[0], b[0]))
    iy = max(0, min(a[3], b[3]) - max(a[1], b[1]))
    i = ix * iy
    u = (a[2] - a[0]) * (a[3] - a[1]) + (b[2] - b[0]) * (b[3] - b[1]) - i
    return i / u if u > 0 else 0


def decode(out, lb, fw, fh, thr, nms=0.45):
    o = out[0]
    cls = o[4:]
    valid = (cls >= 0) & (cls <= 1)
    cls = np.where(valid, cls, -np.inf)
    win = cls.argmax(0)
    score = cls.max(0)
    left, top, sx, sy = lb
    cands = []
    for i in np.nonzero(score >= thr)[0]:
        c = int(win[i])
        if c not in COCO:
            continue
        x, y, w, h = o[0, i], o[1, i], o[2, i], o[3, i]
        if w <= 0 or h <= 0:
            continue
        b = (np.clip((x - w / 2 - left) / sx, 0, fw), np.clip((y - h / 2 - top) / sy, 0, fh),
             np.clip((x + w / 2 - left) / sx, 0, fw), np.clip((y + h / 2 - top) / sy, 0, fh))
        if (b[2] - b[0]) * (b[3] - b[1]) > 0:
            cands.append((float(score[i]), COCO[c], b))
    kept = []
    for c in sorted(cands, key=lambda c: -c[0]):
        if not any(k[1] == c[1] and iou(k[2], c[2]) > nms for k in kept):
            kept.append(c)
    return kept


def detect(sess, bgr, thr=0.05, tiles=None):
    fh, fw = bgr.shape[:2]
    if not tiles:
        x, lb = preprocess(bgr)
        return decode(sess.run(None, {"images": x})[0], lb, fw, fh, thr)
    dets = []
    for (x0, y0, x1, y1) in tiles:
        crop = bgr[y0:y1, x0:x1]
        x, lb = preprocess(crop)
        for s, c, b in decode(sess.run(None, {"images": x})[0], lb, x1 - x0, y1 - y0, thr):
            dets.append((s, c, (b[0] + x0, b[1] + y0, b[2] + x0, b[3] + y0)))
    kept = []
    for c in sorted(dets, key=lambda c: -c[0]):
        if not any(k[1] == c[1] and iou(k[2], c[2]) > 0.45 for k in kept):
            kept.append(c)
    return kept


def size_bucket(b):
    h = b[3] - b[1]
    return "S(<32px)" if h < 32 else ("M(32-96)" if h < 96 else "L(>=96)")


def match(gts, preds, thr, group_g, group_p):
    """Greedy IoU>=0.5 matching for one class group. Returns tp list (gt idx), fp count, unmatched gt idx."""
    g = [i for i, (b, c) in enumerate(gts) if c in group_g]
    ign = [b for b, c in gts if c == "ignore"]
    p = [x for x in preds if x[1] in group_p and x[0] >= thr]
    used, tp, fp = set(), [], 0
    for s, c, b in sorted(p, key=lambda x: -x[0]):
        best, bi = 0.5, None
        for i in g:
            if i in used:
                continue
            v = iou(b, gts[i][0])
            if v >= best:
                best, bi = v, i
        if bi is None:
            if any(iou(b, ib) >= 0.5 for ib in ign):
                continue
            fp += 1
        else:
            used.add(bi)
            tp.append((bi, c))
    return tp, fp, [i for i in g if i not in used]


def ap(scored, npos):
    """scored: list of (score, is_tp). VOC-style all-point AP."""
    if npos == 0:
        return float("nan")
    scored.sort(key=lambda x: -x[0])
    tp = np.cumsum([1 if t else 0 for _, t in scored])
    fp = np.cumsum([0 if t else 1 for _, t in scored])
    rec = tp / npos
    prec = tp / np.maximum(tp + fp, 1)
    mrec = np.concatenate([[0], rec, [1]])
    mpre = np.concatenate([[0], prec, [0]])
    for i in range(len(mpre) - 2, -1, -1):
        mpre[i] = max(mpre[i], mpre[i + 1])
    idx = np.where(mrec[1:] != mrec[:-1])[0]
    return float(np.sum((mrec[idx + 1] - mrec[idx]) * mpre[idx + 1]))


def ap_scores(gts, preds, group_g, group_p):
    g = [i for i, (b, c) in enumerate(gts) if c in group_g]
    ign = [b for b, c in gts if c == "ignore"]
    used, out = set(), []
    for s, c, b in sorted([x for x in preds if x[1] in group_p], key=lambda x: -x[0]):
        best, bi = 0.5, None
        for i in g:
            if i in used:
                continue
            v = iou(b, gts[i][0])
            if v >= best:
                best, bi = v, i
        if bi is None:
            if not any(iou(b, ib) >= 0.5 for ib in ign):
                out.append((s, False))
        else:
            used.add(bi)
            out.append((s, True))
    return out, len(g)


GROUPS = {"vehicle": (VEH_GT, VEH_P), "person": ({"person"}, {"person"}),
          "twowheel": ({"twowheel"}, {"bicycle", "motorcycle"})}


def evaluate(items, sess, transform=None, tiles=None, thr=0.30, detail=False):
    stats = {k: collections.Counter() for k in GROUPS}
    scored = {k: [] for k in GROUPS}
    npos = collections.Counter()
    by = collections.defaultdict(collections.Counter)
    cls_conf = collections.Counter()
    times = []
    for name, gts in items:
        img = imread(os.path.join(IMG_DIR, name))
        if transform:
            img, gts = transform(img, gts)
        t0 = time.perf_counter()
        preds = detect(sess, img, 0.05, tiles(img) if tiles else None)
        times.append(time.perf_counter() - t0)
        per = period(clock(name))
        for k, (gg, gp) in GROUPS.items():
            tp, fp, miss = match(gts, preds, thr, gg, gp)
            stats[k]["tp"] += len(tp); stats[k]["fp"] += fp; stats[k]["fn"] += len(miss)
            sc, n = ap_scores(gts, preds, gg, gp)
            scored[k] += sc; npos[k] += n
            if detail and k == "vehicle":
                for i, c in tp:
                    by[("period", per)]["tp"] += 1
                    by[("size", size_bucket(gts[i][0]))]["tp"] += 1
                    cls_conf[(gts[i][1], c)] += 1
                for i in miss:
                    by[("period", per)]["fn"] += 1
                    by[("size", size_bucket(gts[i][0]))]["fn"] += 1
                by[("period", per)]["fp"] += fp
                by[("period", per)]["imgs"] += 1
    res = {}
    for k in GROUPS:
        s = stats[k]
        p = s["tp"] / max(s["tp"] + s["fp"], 1)
        r = s["tp"] / max(s["tp"] + s["fn"], 1)
        res[k] = dict(tp=s["tp"], fp=s["fp"], fn=s["fn"], precision=round(p, 3), recall=round(r, 3),
                      f1=round(2 * p * r / max(p + r, 1e-9), 3), ap50=round(ap(scored[k], npos[k]), 3))
    res["ms_per_image"] = round(1000 * float(np.median(times)), 1)
    if detail:
        res["breakdown"] = {f"{a}:{b}": dict(v) for (a, b), v in sorted(by.items())}
        res["vehicle_class_confusion"] = {f"{g}->{p}": n for (g, p), n in cls_conf.most_common()}
        # score threshold sweep
        sweep = {}
        for t in (0.2, 0.25, 0.3, 0.4, 0.5, 0.6, 0.7):
            sw = [x for x in scored["vehicle"] if x[0] >= t]
            tp = sum(1 for _, v in sw if v)
            sweep[t] = dict(precision=round(tp / max(len(sw), 1), 3), recall=round(tp / npos["vehicle"], 3))
        res["vehicle_threshold_sweep"] = sweep
    return res


# --- perturbations -----------------------------------------------------------
def darken(img, gts):
    f = (img.astype(np.float32) / 255.0) ** 2.2 * 0.6 * 255
    n = np.random.default_rng(0).normal(0, 6, img.shape)
    return np.clip(f + n, 0, 255).astype(np.uint8), gts

def blur(img, gts):
    return cv2.GaussianBlur(img, (0, 0), 2.5), gts

def jpeg(img, gts):
    ok, buf = cv2.imencode(".jpg", img, [cv2.IMWRITE_JPEG_QUALITY, 15])
    return cv2.imdecode(buf, cv2.IMREAD_COLOR), gts

def sd480(img, gts):
    h, w = img.shape[:2]
    small = cv2.resize(img, (854, 480), interpolation=cv2.INTER_AREA)
    s = 854 / w
    return small, [((b[0] * s, b[1] * s, b[2] * s, b[3] * s), c) for b, c in gts]

def occlude(img, gts):
    """Covers the lower 40% of every labelled object with a gray bar (partial occlusion)."""
    out = img.copy()
    for b, c in gts:
        x0, y0, x1, y1 = map(int, b)
        cut = int(y1 - 0.4 * (y1 - y0))
        out[cut:y1, x0:x1] = 90
    return out, gts

def rain(img, gts):
    rng = np.random.default_rng(1)
    out = img.copy()
    for _ in range(1500):
        x, y = rng.integers(0, img.shape[1]), rng.integers(0, img.shape[0])
        cv2.line(out, (int(x), int(y)), (int(x + 3), int(y + 18)), (200, 200, 200), 1)
    out = cv2.addWeighted(out, 0.8, np.full_like(out, 160), 0.2, 0)
    return out, gts

def two_tiles(img):
    h, w = img.shape[:2]
    return [(0, 0, w // 2 + 64, h), (w // 2 - 64, 0, w, h)]


if __name__ == "__main__":
    items = load()
    print("images", len(items), "objects", sum(len(b) for _, b in items), flush=True)
    print("gt classes", collections.Counter(c for _, b in items for _, c in b), flush=True)
    print("periods", collections.Counter(period(clock(n)) for n, _ in items), flush=True)
    sizes = collections.Counter(size_bucket(b) for _, bs in items for b, c in bs if c in VEH_GT)
    print("vehicle sizes", sizes, flush=True)
    results = {"dataset": dict(images=len(items), periods=dict(collections.Counter(period(clock(n)) for n, _ in items)),
                               vehicle_sizes=dict(sizes),
                               classes=dict(collections.Counter(c for _, b in items for _, c in b)))}
    sess = session(2)

    # latency at different thread counts (model only)
    x, _ = preprocess(imread(os.path.join(IMG_DIR, items[0][0])))
    lat = {}
    for th in (1, 2, 4, 8):
        s = session(th)
        for _ in range(5):
            s.run(None, {"images": x})
        t = []
        for _ in range(60):
            t0 = time.perf_counter(); s.run(None, {"images": x}); t.append(time.perf_counter() - t0)
        lat[th] = round(1000 * float(np.median(t)), 2)
    results["model_latency_ms_by_threads"] = lat
    print("latency", lat, flush=True)

    results["baseline"] = evaluate(items, sess, detail=True)
    print("baseline", json.dumps(results["baseline"], ensure_ascii=False), flush=True)

    results["two_tiles"] = evaluate(items, sess, tiles=two_tiles, detail=True)
    print("two_tiles", json.dumps(results["two_tiles"], ensure_ascii=False), flush=True)

    day = [it for it in items if period(clock(it[0])) == "day"]
    random.Random(7).shuffle(day)
    sub = day[:200]
    results["robust_subset"] = len(sub)
    results["robust"] = {"clean": evaluate(sub, sess)}
    for name, fn in [("darken_noise", darken), ("blur", blur), ("jpeg_q15", jpeg), ("sd_480p", sd480),
                     ("occlude_40pct", occlude), ("rain_fog", rain)]:
        results["robust"][name] = evaluate(sub, sess, transform=fn)
        print(name, results["robust"][name]["vehicle"], flush=True)

    json.dump(results, open(OUT, "w", encoding="utf-8"), ensure_ascii=False, indent=1)
    print("done", flush=True)
