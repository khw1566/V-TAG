import sqlite3, sys, json, subprocess, collections, os
import numpy as np, cv2
b, out = sys.argv[1], sys.argv[2]
V = r"C:/Users/khw/Desktop/V-TAG/테스트용 영상 파일"
videos = {"road": "도로변.mp4", "easy": "저난이도 분석영상.mp4", "hard": "혼잡한 고난이도 분석영상.mp4"}
os.makedirs(out, exist_ok=True)
for key, name in videos.items():
    c = sqlite3.connect(f"{b}/{key}-full.db")
    frames = collections.defaultdict(list)
    for (p,) in c.execute("select payload from results where kind='Detection'"):
        d = json.loads(p)
        f = d["Frame"]
        frames[f["Pts"] * f["Numerator"] / f["Denominator"]].append(d)
    times = sorted(frames)
    picks = [times[int(i * (len(times) - 1) / 3)] for i in range(4)]
    tiles = []
    for t in picks:
        raw = subprocess.run(["ffmpeg", "-v", "error", "-ss", f"{t:.3f}", "-i", f"{V}/{name}", "-frames:v", "1",
                              "-f", "image2pipe", "-c:v", "png", "pipe:1"], capture_output=True).stdout
        img = cv2.imdecode(np.frombuffer(raw, np.uint8), cv2.IMREAD_COLOR)
        for d in frames[t]:
            x, y, w, h = (d["Box"][k] for k in ("X", "Y", "Width", "Height"))
            col = (0, 200, 255) if d["ObjectClass"] != "Person" else (80, 220, 80)
            cv2.rectangle(img, (int(x), int(y)), (int(x + w), int(y + h)), col, 2)
            cv2.putText(img, f'{d["ObjectClass"][:3]} {d["Score"]:.2f}', (int(x), int(y) - 3),
                        cv2.FONT_HERSHEY_SIMPLEX, 0.45, col, 1)
        cv2.putText(img, f"t={t:.1f}s n={len(frames[t])}", (8, 22), cv2.FONT_HERSHEY_SIMPLEX, 0.7, (255, 255, 255), 2)
        img = cv2.resize(img, (800, int(img.shape[0] * 800 / img.shape[1])))
        tiles.append(img)
    h = max(t.shape[0] for t in tiles)
    tiles = [cv2.copyMakeBorder(t, 0, h - t.shape[0], 0, 0, cv2.BORDER_CONSTANT) for t in tiles]
    sheet = np.vstack([np.hstack(tiles[:2]), np.hstack(tiles[2:])])
    ok, buf = cv2.imencode(".png", sheet)
    buf.tofile(os.path.join(out, f"{key}.png"))
    print(key, len(times), "frames with detections")
