"""Start, stop and resume The Bazaar with the plugin, keeping each session's recording.

    python3 game.py restart     # save the recording, quit, reinstall the plugin, launch, resume the run
    python3 game.py play        # the same for playing by hand: no bot flags left behind, no Resume pressed
    python3 game.py stop        # save the recording and quit
    python3 game.py resume      # on the main menu: press Resume

Recordings are moved to .cache/bazaar_plugin/recordings/<timestamp>/ so a new session starts clean.
"""
import os
import shutil
import subprocess
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import bazaar_ctl  # noqa: E402

HERE = os.path.dirname(os.path.abspath(__file__))
GAME = bazaar_ctl.state_text.GAME
STATE_DIR = bazaar_ctl.STATE_DIR
RECORDINGS = os.path.join(HERE, "..", "..", ".cache", "bazaar_plugin", "recordings")
LOG = os.path.join(GAME, "BepInEx", "LogOutput.log")


def running() -> bool:
    return subprocess.run(["pgrep", "-f", "TheBazaar.app/Contents/MacOS"], capture_output=True).returncode == 0


def save_recording():
    if not os.path.isdir(STATE_DIR) or not any(f.endswith(".jsonl") for f in os.listdir(STATE_DIR)):
        return
    target = os.path.join(RECORDINGS, time.strftime("%Y%m%d_%H%M%S"))
    os.makedirs(target, exist_ok=True)
    for name in os.listdir(STATE_DIR):
        if name.endswith((".jsonl", ".json")) or name in ("shots", "video"):
            shutil.move(os.path.join(STATE_DIR, name), os.path.join(target, name))
    print(f"recording saved to {os.path.relpath(target, HERE)}")


def stop():
    # Quit first: on the way out the plugin closes the video and writes its last lines.
    if running():
        subprocess.run(["osascript", "-e", 'tell application id "com.TempoStorm.TheBazaar" to quit'])
        for _ in range(30):
            if not running():
                break
            time.sleep(1)
    print("game stopped" if not running() else "game still running!")
    save_recording()


def launch():
    if os.path.exists(LOG):
        os.remove(LOG)
    subprocess.Popen(["./run_bepinex.sh"], cwd=GAME, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                     start_new_session=True)
    for _ in range(90):
        if os.path.exists(LOG) and "writing run state" in open(LOG, errors="ignore").read():
            print("plugin loaded")
            return
        time.sleep(1)
    raise SystemExit("plugin did not load; see BepInEx/LogOutput.log")


def resume(timeout: float = 120):
    bridge = bazaar_ctl.Bridge()
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            labels = [r["text"] for r in bridge.ui() if r["clickable"]]
        except (RuntimeError, TimeoutError, FileNotFoundError):
            labels = []
        if "Resume" in labels:
            bridge.click("Resume", settle=False)
            break
        time.sleep(3)
    else:
        raise SystemExit("no Resume button on the main menu")
    for _ in range(60):
        if os.path.exists(os.path.join(STATE_DIR, "state.json")):
            time.sleep(4)
            state = bridge.state()
            print("resumed:", state.get("app_state"), (state.get("state") or {}).get("name"), state.get("run"))
            return
        time.sleep(1)
    raise SystemExit("resumed but no state arrived")


def main():
    verb = sys.argv[1] if len(sys.argv) > 1 else "restart"
    if verb == "stop":
        stop()
    elif verb == "resume":
        resume()
    elif verb == "play":
        # A bot that was killed leaves autoplay.flag / capture.flag behind: hover pauses and
        # card tooltips would stay off for the person at the screen.
        stop()
        for name in ("autoplay.flag", "capture.flag", "video.flag"):
            if os.path.exists(os.path.join(STATE_DIR, name)):
                os.remove(os.path.join(STATE_DIR, name))
        subprocess.run([os.path.join(HERE, "install_plugin.sh")], check=True, stdout=subprocess.DEVNULL, env={**os.environ, "GAME": GAME})
        launch()
        print("play as usual; every move goes to actions.jsonl. Afterwards: python3 game.py stop")
    elif verb == "restart":
        stop()
        subprocess.run([os.path.join(HERE, "install_plugin.sh")], check=True, stdout=subprocess.DEVNULL, env={**os.environ, "GAME": GAME})
        launch()
        resume()
    else:
        sys.exit(__doc__)


if __name__ == "__main__":
    main()
