"""AlphaBazaar's HUD as an independent, always-on-top OS window (tkinter).

The plugin draws nothing inside the game (no canvas, no panel, no glow): this window is the only place the
recommendations are shown, so a capture of the game stays clean. It reads and writes exactly the files
drive.py and the plugin share:

    <state>/highlight.json   what drive.py recommends: t, ttl_ms, card_id, button, label, phase, status,
                             value, sell_target, model, top[{label, prob, chosen}]
    <state>/ai_mode.json     {"mode": "off" | "advisor" | "auto", ...} written by the three mode buttons,
                             plus autoplay.flag created/removed as drive.py reads it

    .venv\\Scripts\\python.exe python\\hud\\hud_window.py                 # state dir from BAZAAR_GAME
    .venv\\Scripts\\python.exe python\\hud\\hud_window.py --state-dir "...\\BepInEx\\bazaar_state"
"""
import argparse
import json
import os
import sys
import time
import tkinter as tk
import tkinter.font as tkfont

HERE = os.path.dirname(os.path.abspath(__file__))

MODE_KEYS = ("off", "advisor", "auto")
MODE_LABELS = ("关闭", "仅提示", "自动打")

# Colours of the plugin's AiHud (transparent colours pre-blended over the panel colour).
INNER_BG = "#11121b"
HEADER_BG = "#211d17"
TOP_BAR = 3
TITLE_FG = "#fcf5e0"
MODEL_FG = "#c4b8a8"
ACCENT = {"auto": "#43e08f", "advisor": "#ffd63d", "off": "#858c9e"}
DOT = {"auto": "#4ce090", "advisor": "#fcd34d", "off": "#9ca3af"}
MODE_BG = {"off": "#595e6e", "advisor": "#9e7314", "auto": "#1c7a4f"}
MODE_BORDER = {"off": "#bfc4d6", "advisor": "#ffdb42", "auto": "#57f0a3"}
MODE_IDLE_BG = "#262633"
MODE_IDLE_BORDER = "#525466"
MODE_IDLE_FG = "#c2c4d1"
ROW_BG = "#262636"
ROW_FILL_CHOSEN = "#836830"
ROW_FILL_OTHER = "#3d3c44"
ROW_STRIP = "#ffe047"
ROW_FG_CHOSEN = "#fff5b8"
ROW_FG_OTHER = "#dbdbe3"
PCT_FG = "#ffe06b"
PHASE_FG = "#d1ccbd"
VAL_FG = "#ffe06b"
SELL_FG = "#ffe67a"
LAYOUT_TITLE_FG = "#ffd76a"
LAYOUT_FG = "#e6e1d6"
FOOTER_FG = "#d1ccbd"
BTN_BG = "#383640"
BTN_FG = "#ffffff"
FOOTER = {"auto": "▶ 自动托管中 · 点「仅提示」随时接管",
          "advisor": "★ 按推荐手动点击即可 · 全程只在悬浮窗显示",
          "off": "■ 点「仅提示」开启军师模式"}

POLL_MS = 120


def default_state_dir():
    """$BAZAAR_GAME/BepInEx/bazaar_state, as the rest of python/ resolves it."""
    game = os.environ.get("BAZAAR_GAME")
    if not game:
        candidates = [
            os.path.expanduser("~/Library/Application Support/Steam/steamapps/common/The Bazaar"),
            r"C:\Program Files (x86)\Steam\steamapps\common\The Bazaar",
        ]
        game = next((p for p in candidates if os.path.isdir(p)), candidates[0])
    return os.path.join(game, "BepInEx", "bazaar_state")


def load_json(path):
    for attempt in range(3):
        try:
            with open(path, encoding="utf-8") as f:
                return json.load(f)
        except FileNotFoundError:
            return None
        except (OSError, json.JSONDecodeError):
            if attempt == 2:
                return None
            time.sleep(0.01)


def write_mode(state_dir, mode):
    """ai_mode.json + autoplay.flag, exactly what the plugin's SetMode and drive.py's _sync_autoplay_flag do."""
    path = os.path.join(state_dir, "ai_mode.json")
    tmp = path + ".tmp"
    try:
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump({"mode": mode, "updated_ms": int(time.time() * 1000), "source": "window"}, f)
        for _attempt in range(8):  # the driver may be opening the file at that moment (Windows)
            try:
                os.replace(tmp, path)
                break
            except PermissionError:
                time.sleep(0.05)
    except OSError:
        pass
    flag = os.path.join(state_dir, "autoplay.flag")
    try:
        os.makedirs(state_dir, exist_ok=True)
        if mode == "auto":
            if not os.path.exists(flag):
                open(flag, "w").close()
        elif os.path.exists(flag):
            os.remove(flag)
    except OSError:
        pass


class HudWindow:
    """The panel: header + mode buttons + phase/value + top-3 bars + optional sell hint + footer."""

    def __init__(self, root, state_dir):
        self.root = root
        self.state_dir = state_dir
        self.mode = "advisor"
        self._mode_mtime = None
        self._hl_mtime = None
        self.highlight = {}
        self.collapsed = False
        self._drag = None
        self._hit = []
        self._sig = None
        self._pos_file = os.path.join(state_dir, "hud_window.json")

        root.overrideredirect(True)
        root.attributes("-topmost", True)
        try:
            root.attributes("-alpha", 0.96)
        except tk.TclError:
            pass
        root.configure(bg=INNER_BG)

        self.s = min(1.40, max(0.85, root.winfo_screenheight() / 1080.0))
        families = set(tkfont.families(root))
        self.family = next((f for f in ("Microsoft YaHei UI", "Microsoft YaHei", "PingFang SC",
                                        "Noto Sans CJK SC", "Segoe UI", "Helvetica") if f in families), "")
        self._fonts = {}
        self.canvas = tk.Canvas(root, highlightthickness=0, bd=0, bg=INNER_BG)
        self.canvas.pack(fill="both", expand=True)
        self._place_initial()

        self.canvas.bind("<ButtonPress-1>", self._on_press)
        self.canvas.bind("<B1-Motion>", self._on_drag)
        self.canvas.bind("<ButtonRelease-1>", self._on_release)
        root.bind("<Escape>", lambda _e: self.close())
        self.refresh(force=True)

    # --- layout helpers -----------------------------------------------------------------------------
    def font(self, px, bold=False):
        key = (int(round(px)), bool(bold))
        if key not in self._fonts:
            self._fonts[key] = tkfont.Font(root=self.root, family=self.family, size=-max(9, key[0]),
                                           weight="bold" if bold else "normal")
        return self._fonts[key]

    def _place_initial(self):
        width = int(388 * self.s)
        pos = None
        try:
            with open(self._pos_file, encoding="utf-8") as f:
                pos = json.load(f)
        except (OSError, json.JSONDecodeError):
            pos = None
        x, y = 22, 82
        if isinstance(pos, dict):
            try:
                sx, sy = int(pos["x"]), int(pos["y"])
                if -width + 80 < sx < self.root.winfo_screenwidth() - 80 and -10 < sy < self.root.winfo_screenheight() - 40:
                    x, y = sx, sy
            except (KeyError, TypeError, ValueError):
                pass
        self.x, self.y = x, y
        self.root.geometry(f"{width}x{int(42 * self.s)}+{x}+{y}")

    def _save_pos(self):
        try:
            os.makedirs(self.state_dir, exist_ok=True)
            with open(self._pos_file, "w", encoding="utf-8") as f:
                json.dump({"x": self.x, "y": self.y}, f)
        except OSError:
            pass

    # --- files --------------------------------------------------------------------------------------
    def _poll(self):
        mode_path = os.path.join(self.state_dir, "ai_mode.json")
        try:
            mt = os.path.getmtime(mode_path)
            if mt != self._mode_mtime:
                self._mode_mtime = mt
                m = str((load_json(mode_path) or {}).get("mode") or "").strip().lower()
                if m in MODE_KEYS:
                    self.mode = m
        except OSError:
            pass
        hl_path = os.path.join(self.state_dir, "highlight.json")
        try:
            mt = os.path.getmtime(hl_path)
            if mt != self._hl_mtime:
                self._hl_mtime = mt
                self.highlight = load_json(hl_path) or {}
        except OSError:
            if self._hl_mtime is not None:
                self._hl_mtime = None
                self.highlight = {}

    def _fresh(self):
        """Freshness exactly as Highlight.IsFresh() in the plugin."""
        t = int(self.highlight.get("t") or 0)
        ttl = int(self.highlight.get("ttl_ms") or 8000)
        age = int(time.time() * 1000) - t
        return t > 0 and -1000 <= age <= ttl

    def set_mode(self, mode):
        if mode not in MODE_KEYS:
            return
        self.mode = mode
        write_mode(self.state_dir, mode)
        try:
            self._mode_mtime = os.path.getmtime(os.path.join(self.state_dir, "ai_mode.json"))
        except OSError:
            self._mode_mtime = None
        self.refresh(force=True)

    def close(self):
        self._save_pos()
        try:
            self.root.destroy()
        except tk.TclError:
            pass

    # --- what the panel shows (UpdateHudPanel in the plugin) ----------------------------------------
    def _model(self):
        h = self.highlight
        mode = self.mode
        fresh = self._fresh()
        top = [c for c in (h.get("top") or []) if isinstance(c, dict)]
        count = 0 if (mode == "off" or not fresh) else min(3, len(top))
        phase_raw, status_raw = h.get("phase"), h.get("status")
        phase = "状态：已关闭" if mode == "off" else (
            phase_raw if (phase_raw and fresh) else (status_raw or "等待决策局面..."))
        value = h.get("value")
        val = f"估值 {float(value):.2f}" if (mode != "off" and fresh and value is not None) else ""
        rows = []
        for i in range(3):
            if i < count:
                c = top[i]
                p = min(1.0, max(0.0, float(c.get("prob") or 0)))
                chosen = bool(c.get("chosen"))
                rows.append({"text": ("★ " if chosen else f"{i + 1}. ") + str(c.get("label") or ""),
                             "prob": p, "chosen": chosen, "pct": f"{p * 100:.0f}%"})
            elif i == 0:
                text = "已暂停 AI 推理与推荐提示" if mode == "off" else (
                    status_raw if (status_raw and fresh) else "等待下一个可决策页面...")
                rows.append({"text": text, "prob": 0.0, "chosen": False, "pct": ""})
            else:
                rows.append(None)
        sell_raw = h.get("sell_target")
        sell = sell_raw if (mode != "off" and fresh and sell_raw) else None
        layout = [str(x) for x in (h.get("layout") or []) if x] if (mode != "off" and fresh) else []
        return {"mode": mode, "fresh": fresh, "count": count, "phase": phase, "val": val, "rows": rows,
                "sell": sell, "layout": layout[:12], "model": h.get("model") or "", "collapsed": self.collapsed}

    def refresh(self, force=False):
        m = self._model()
        sig = json.dumps(m, sort_keys=True, ensure_ascii=False)
        if not force and sig == self._sig:
            return
        self._sig = sig
        self._draw(m)

    # --- drawing ------------------------------------------------------------------------------------
    def _truncate(self, text, font, max_w):
        text = str(text or "")
        if not text or font.measure(text) <= max_w:
            return text
        lo, hi = 0, len(text)
        while lo < hi:
            mid = (lo + hi + 1) // 2
            if font.measure(text[:mid] + "…") <= max_w:
                lo = mid
            else:
                hi = mid - 1
        return text[:lo] + "…"

    def _draw(self, m):
        s = self.s
        c = self.canvas
        collapsed = m["collapsed"]
        has_sell = bool(m["sell"]) and not collapsed
        layout = m["layout"] if not collapsed else []
        w = int(388 * s)
        if collapsed:
            h = int(42 * s)
        else:
            content = 164 * s + (26 * s if has_sell else 0)
            if layout:
                content += (20 + 19 * len(layout)) * s
            h = int(4 + content + 80 * s)
        accent = ACCENT.get(m["mode"], ACCENT["off"])
        c.delete("all")
        self._hit = []
        c.configure(width=w, height=h, bg=accent)
        self.root.geometry(f"{w}x{h}+{self.x}+{self.y}")
        c.create_rectangle(2, 2, w - 2, h - 2, fill=INNER_BG, outline="")
        c.create_rectangle(2, 2, w - 2, 2 + TOP_BAR, fill=accent, outline="")

        # header bar: drag area, collapse and close buttons
        hy0, hy1 = 2 + TOP_BAR, 2 + TOP_BAR + 36 * s
        c.create_rectangle(2, hy0, w - 2, hy1, fill=HEADER_BG, outline="")
        bw, bh = 26 * s, 24 * s
        cy0 = (hy0 + hy1) / 2 - bh / 2
        cy1 = cy0 + bh
        close_x1 = w - 2 - 8 * s
        close_x0 = close_x1 - bw
        col_x1 = close_x0 - 4 * s
        col_x0 = col_x1 - bw
        for x0, x1, symbol, action in ((close_x0, close_x1, "✕", "close"),
                                       (col_x0, col_x1, "+" if collapsed else "—", "collapse")):
            c.create_rectangle(x0, cy0, x1, cy1, fill=BTN_BG, outline="")
            c.create_text((x0 + x1) / 2, (cy0 + cy1) / 2, text=symbol, fill=BTN_FG, font=self.font(14 * s, True))
            self._hit.append((x0, cy0, x1, cy1, action))
        ty = (hy0 + hy1) / 2
        dot_x = 2 + 12 * s
        c.create_oval(dot_x, ty - 5 * s, dot_x + 10 * s, ty + 5 * s, fill=DOT.get(m["mode"], DOT["off"]), outline="")
        title_font = self.font(16 * s, True)
        tx = dot_x + 17 * s
        c.create_text(tx, ty, anchor="w", text="AlphaBazaar", fill=TITLE_FG, font=title_font)
        if m["model"]:
            c.create_text(tx + title_font.measure("AlphaBazaar") + 10 * s, ty, anchor="w", text=m["model"],
                          fill=MODEL_FG, font=self.font(13 * s))
        if collapsed:
            return

        bx0, bx1 = 2 + 12 * s, w - 2 - 12 * s
        body_top = 2 + 44 * s
        body_bottom = h - 2 - 8 * s

        # three mode buttons
        gap = 4 * s
        btn_w = (bx1 - bx0 - 2 * gap) / 3
        b_h = 30 * s
        for i, key in enumerate(MODE_KEYS):
            x0 = bx0 + i * (btn_w + gap)
            x1 = x0 + btn_w
            active = m["mode"] == key
            c.create_rectangle(x0 + 1.5, body_top + 1.5, x1 - 1.5, body_top + b_h - 1.5,
                               fill=MODE_BG[key] if active else MODE_IDLE_BG,
                               outline=MODE_BORDER[key] if active else MODE_IDLE_BORDER,
                               width=max(1, round(1.5 * s)))
            c.create_text((x0 + x1) / 2, body_top + b_h / 2, text=MODE_LABELS[i],
                          fill="#ffffff" if active else MODE_IDLE_FG, font=self.font(14.5 * s, True))
            self._hit.append((x0, body_top, x1, body_top + b_h, "mode:" + key))

        # phase + value
        py = body_top + 38 * s + 11 * s
        c.create_text(bx0, py, anchor="w", text=self._truncate(m["phase"], self.font(13.5 * s), bx1 - bx0 - 84 * s),
                      fill=PHASE_FG, font=self.font(13.5 * s))
        if m["val"]:
            c.create_text(bx1, py, anchor="e", text=m["val"], fill=VAL_FG, font=self.font(13.5 * s, True))

        # top-3 candidate bars
        row_w = bx1 - bx0
        for i, row in enumerate(m["rows"]):
            if row is None:
                continue
            y0 = body_top + (66 + i * 32) * s
            y1 = y0 + 27 * s
            c.create_rectangle(bx0, y0, bx1, y1, fill=ROW_BG, outline="")
            if m["count"] > i and row["prob"] > 0:
                c.create_rectangle(bx0, y0, bx0 + row_w * max(0.01, row["prob"]), y1,
                                   fill=ROW_FILL_CHOSEN if row["chosen"] else ROW_FILL_OTHER, outline="")
            if m["count"] > i and row["chosen"]:
                c.create_rectangle(bx0, y0, bx0 + 3.5 * s, y1, fill=ROW_STRIP, outline="")
            lbl_font = self.font(14 * s, row["chosen"])
            c.create_text(bx0 + 10 * s, (y0 + y1) / 2, anchor="w",
                          text=self._truncate(row["text"], lbl_font, row_w - 60 * s),
                          fill=ROW_FG_CHOSEN if row["chosen"] else ROW_FG_OTHER, font=lbl_font)
            if row["pct"]:
                c.create_text(bx1 - 8 * s, (y0 + y1) / 2, anchor="e", text=row["pct"],
                              fill=PCT_FG, font=self.font(13.5 * s, True))

        # optional sell-before-target hint
        if has_sell:
            c.create_text(bx0 + 2 * s, body_top + 164 * s + 11 * s, anchor="w",
                          text=self._truncate(f"↳ {m['sell']}", self.font(13 * s, True), row_w - 4 * s),
                          fill=SELL_FG, font=self.font(13 * s, True))

        # placement (摆盘) hint: the bridge's Arrange / BeforeFight moves
        if layout:
            y = body_top + 164 * s + (26 * s if has_sell else 0)
            c.create_text(bx0 + 2 * s, y + 9 * s, anchor="w", text="摆盘建议：",
                          fill=LAYOUT_TITLE_FG, font=self.font(13 * s, True))
            for i, line in enumerate(layout):
                c.create_text(bx0 + 12 * s, y + 18 * s + i * 19 * s + 9.5 * s, anchor="w",
                              text=self._truncate("· " + line, self.font(13 * s), row_w - 14 * s),
                              fill=LAYOUT_FG, font=self.font(13 * s))

        # footer
        c.create_text(bx0, body_bottom - 11 * s, anchor="w", text=FOOTER.get(m["mode"], ""),
                      fill=FOOTER_FG, font=self.font(13 * s))

    # --- mouse --------------------------------------------------------------------------------------
    def _on_press(self, e):
        for x0, y0, x1, y1, action in self._hit:
            if x0 <= e.x <= x1 and y0 <= e.y <= y1:
                if action == "close":
                    self.close()
                elif action == "collapse":
                    self.collapsed = not self.collapsed
                    self.refresh()
                elif action.startswith("mode:"):
                    self.set_mode(action.split(":", 1)[1])
                return
        if e.y <= 2 + TOP_BAR + 36 * self.s:  # header: drag the window
            self._drag = (e.x_root - self.x, e.y_root - self.y)

    def _on_drag(self, e):
        if not self._drag:
            return
        dx, dy = self._drag
        self.x, self.y = e.x_root - dx, e.y_root - dy
        self.root.geometry(f"+{self.x}+{self.y}")

    def _on_release(self, _e):
        if self._drag:
            self._drag = None
            self._save_pos()

    # --- loop ---------------------------------------------------------------------------------------
    def tick(self):
        self._poll()
        self.refresh()
        self.root.after(POLL_MS, self.tick)


def main():
    parser = argparse.ArgumentParser(description="AlphaBazaar HUD as an independent always-on-top window")
    parser.add_argument("--state-dir", default=None,
                        help="BepInEx/bazaar_state folder (default: $BAZAAR_GAME/BepInEx/bazaar_state)")
    parser.add_argument("--seconds", type=float, default=0, help="quit after this many seconds (for tests)")
    args = parser.parse_args()
    state_dir = os.path.abspath(args.state_dir or default_state_dir())
    if os.name == "nt":
        try:
            import ctypes
            ctypes.windll.shcore.SetProcessDpiAwareness(1)  # crisp text, real pixel sizes
        except Exception:
            pass
    root = tk.Tk()
    root.title("AlphaBazaar HUD")
    hud = HudWindow(root, state_dir)
    if args.seconds > 0:
        root.after(int(args.seconds * 1000), hud.close)
    root.after(POLL_MS, hud.tick)
    root.mainloop()


if __name__ == "__main__":
    main()
