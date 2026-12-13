import sys, os, time, json
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import numpy as np
import evaluate as E

items = E.load()
img = E.imread(os.path.join(E.IMG_DIR, items[0][0]))
x, _ = E.preprocess(img)
res = {}
for th in (1, 2, 4, 8):
    s = E.session(th)
    for _ in range(10):
        s.run(None, {"images": x})
    t = []
    for _ in range(100):
        t0 = time.perf_counter(); s.run(None, {"images": x}); t.append(time.perf_counter() - t0)
    res[f"model_ms_threads{th}"] = round(1000 * float(np.median(t)), 2)
t = []
for _ in range(30):
    t0 = time.perf_counter(); E.preprocess(img); t.append(time.perf_counter() - t0)
res["python_preprocess_ms"] = round(1000 * float(np.median(t)), 2)

# 2x2 tiles on the full set, for the improvement estimate
def four(im):
    h, w = im.shape[:2]
    return [(0, 0, w // 2 + 64, h // 2 + 64), (w // 2 - 64, 0, w, h // 2 + 64),
            (0, h // 2 - 64, w // 2 + 64, h), (w // 2 - 64, h // 2 - 64, w, h)]
sess = E.session(2)
r = E.evaluate(items, sess, tiles=four, detail=True)
res["four_tiles"] = r
print(json.dumps(res, ensure_ascii=False))
json.dump(res, open(sys.argv[3], "w", encoding="utf-8"), ensure_ascii=False, indent=1)
