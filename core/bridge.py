# bridge.py — HWInfo Monitor v0.7.2 Beta
import atexit
import ctypes
import hashlib
import json
import secrets
import threading
import os
import subprocess
import sys
import time
import urllib.request

from .constants import BRIDGE_PORT
from .paths import get_base_path

# ── Shared secret — generated once per app launch ─────────────────────────────
_BRIDGE_TOKEN = secrets.token_hex(32)   # 256-bit random token


def get_bridge_token() -> str:
    """Public accessor so stress_manager and app.py can inject the auth header."""
    return _BRIDGE_TOKEN


def _is_admin() -> bool:
    """Return True if the current process has administrator privileges."""
    try:
        return bool(ctypes.windll.shell32.IsUserAnAdmin())
    except Exception:
        return False


def _relaunch_as_admin() -> None:
    """Re-launch the current process elevated via ShellExecute RunAs.

    This triggers the UAC prompt. The original (non-elevated) process exits
    immediately after spawning the elevated one.
    """
    script = os.path.abspath(sys.argv[0])
    params = " ".join(f'"{a}"' for a in sys.argv[1:])
    # Use the Python executable that is running us, or the frozen .exe
    exe = sys.executable
    ctypes.windll.shell32.ShellExecuteW(
        None,           # hwnd
        "runas",        # verb — triggers UAC
        exe,            # file
        f'"{script}" {params}',  # params
        None,           # working dir (inherit)
        1,              # SW_NORMAL
    )
    sys.exit(0)


def ensure_admin() -> None:
    """Call this at app startup. If not admin, re-launch elevated and exit."""
    if not _is_admin():
        _relaunch_as_admin()


SAMPLE_INTERVAL = 1.0   # seconds between samples (HWiNFO/GPU-Z style 1 Hz)
_STALE_AFTER    = 5.0   # snapshot older than this = bridge considered down

# Plausible ranges per sensor type — readings outside are sensor glitches
# (e.g. a one-off 6000 W SMU read) and are kept out of min/max/avg.
SANE_RANGES = {
    "temperature": (1,     150),
    "load":        (0,     100),
    "clock":       (1,   50000),    # GDDR6X effective clocks exceed 10 GHz
    "fan":         (0,   20000),
    "control":     (0,     100),
    "voltage":     (0,      30),
    "power":       (0,    2000),
    "current":     (0,     600),
    "level":       (0,     100),
}


def is_sane(val, stype) -> bool:
    if not isinstance(val, (int, float)) or val != val:   # None / NaN
        return False
    lo, hi = SANE_RANGES.get(str(stype).lower(), (-1e12, 1e12))
    return lo <= val <= hi


def sensor_uid_list(hw_key, sensors):
    """Stable per-sensor ids for one hardware key.

    Several sensors can share a Name (e.g. 7x "D3D Copy", or "GPU Fan 1" as
    both Fan and Control), so the id is (hw_key, Type, Name, occurrence).
    """
    seen = {}
    uids = []
    for s in sensors:
        base = (hw_key, s.get("Type", ""), s.get("Name", ""))
        n = seen.get(base, 0)
        seen[base] = n + 1
        uids.append(base + (n,))
    return uids


class BridgeManager:
    def __init__(self, port=BRIDGE_PORT):
        self.port = port
        self._bridge_proc = None
        self._bridge_data = {}
        self._lock = threading.Lock()
        # ── Background sampler state ──────────────────────────────────────────
        self._sampler_thread = None
        self._sampler_stop   = threading.Event()
        self._last_ok        = 0.0      # monotonic time of last good /sensors
        self._sample_count   = 0
        self._cached_cpu_temp = None
        self._cached_mobo     = {}
        self._cached_timings  = {}
        self._cached_status   = {}      # /status: admin + PawnIO driver state
        # uid -> [min, max, sum, count]; fed from every sample, not just the UI
        self._stats       = {}
        self._stats_since = time.time()
        atexit.register(self.stop)

    # ── Authenticated HTTP helper ──────────────────────────────────────────────
    def _make_request(self, path: str, timeout: float = 2):
        """urlopen with X-HardwareToad-Token header injected."""
        url = f"http://127.0.0.1:{self.port}{path}"
        req = urllib.request.Request(url, headers={"X-HardwareToad-Token": _BRIDGE_TOKEN})
        return urllib.request.urlopen(req, timeout=timeout)

    # ── LHMBridge integrity check ─────────────────────────────────────────────
    @staticmethod
    def _verify_bridge_integrity(path: str) -> bool:
        """SHA256-check LHMBridge.exe against a stored hash.

        On first run the hash is recorded. Subsequent runs compare against it.
        Returns True if the binary is unmodified (or first run).
        """
        hash_file = os.path.join(os.path.dirname(path), "LHMBridge.sha256")
        try:
            sha = hashlib.sha256()
            with open(path, "rb") as f:
                for chunk in iter(lambda: f.read(65536), b""):
                    sha.update(chunk)
            current = sha.hexdigest()

            if not os.path.exists(hash_file):
                # First run — store hash
                with open(hash_file, "w") as f:
                    f.write(current)
                return True

            with open(hash_file, "r") as f:
                stored = f.read().strip()

            if current != stored:
                import tkinter.messagebox as mb
                mb.showerror(
                    "HardwareToad — Security Warning",
                    "LHMBridge.exe has been modified since installation.\n\n"
                    "The application will not start for your safety.\n"
                    "Please reinstall HardwareToad.",
                )
                return False
            return True
        except Exception:
            # Fail closed — if we can't verify, don't trust it
            return False

    @property
    def data(self):
        return self._bridge_data

    def _get_bridge_path(self):
        exe_dir = (
            os.path.dirname(sys.executable)
            if getattr(sys, "frozen", False)
            else os.path.dirname(os.path.abspath(__file__))
        )
        for p in [
            os.path.join(exe_dir, "_internal", "LHMBridge", "LHMBridge.exe"),
            os.path.join(exe_dir, "_internal", "dist", "LHMBridge", "LHMBridge.exe"),
            os.path.join(exe_dir, "LHMBridge", "LHMBridge.exe"),
            os.path.join(get_base_path(), "LHMBridge", "LHMBridge.exe"),
            # Source checkout: `python main.py` without dev.bat
            os.path.join(get_base_path(), "dist", "LHMBridge", "LHMBridge.exe"),
        ]:
            if os.path.exists(p):
                return p
        return None

    def _windows_startup_info(self):
        if not hasattr(subprocess, "STARTUPINFO"):
            return None, 0
        si = subprocess.STARTUPINFO()
        si.dwFlags |= subprocess.STARTF_USESHOWWINDOW
        si.wShowWindow = subprocess.SW_HIDE
        creationflags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
        return si, creationflags

    def _launch_bridge_elevated(self, path: str) -> bool:
        """Launch LHMBridge.exe elevated via ShellExecute RunAs.

        Used as fallback when the current process is NOT admin.
        Because ShellExecuteW spawns an independent process we can't hold a
        Popen handle — we just wait for /ready instead.

        The auth token is written to a temp file (not CLI args, which are
        visible to all local processes via WMI). The bridge reads and deletes
        the file on startup.
        Returns True if the bridge becomes reachable within ~15 s.
        """
        # Write token to temp file — bridge reads & deletes it at startup
        import tempfile
        token_file = os.path.join(tempfile.gettempdir(), "hardwaretoad_token.tmp")
        try:
            with open(token_file, "w") as f:
                f.write(_BRIDGE_TOKEN)
        except Exception:
            pass

        ret = ctypes.windll.shell32.ShellExecuteW(
            None,
            "runas",
            path,
            f"--port={self.port} --token-file=\"{token_file}\"",
            None,
            0,  # SW_HIDE
        )
        # ShellExecuteW returns >32 on success
        if ret <= 32:
            return False

        # Wait for /ready
        for _ in range(30):
            time.sleep(0.5)
            try:
                r = urllib.request.urlopen(
                    f"http://127.0.0.1:{self.port}/ready", timeout=1
                )
                if r.read().decode() == "true":
                    return True
            except Exception:
                pass
        return False

    def start(self):
        """Start LHMBridge if not already running, then wait for sensor data."""
        # ── Already running? (dev.bat pre-launched it) ────────────────────────
        try:
            r = self._make_request("/ready", timeout=1)
            if r.read().decode() == "true":
                for _ in range(20):
                    time.sleep(0.5)
                    try:
                        r2 = self._make_request("/sensors", timeout=2)
                        data = json.loads(r2.read())
                        if len(data) > 2:
                            with self._lock:
                                self._bridge_data = data
                            return True
                    except Exception:
                        pass
                return True
        except Exception:
            pass

        path = self._get_bridge_path()
        if not path:
            return False

        # ── Integrity check ───────────────────────────────────────────────────
        if not self._verify_bridge_integrity(path):
            return False

        # ── Launch bridge ─────────────────────────────────────────────────────
        # The LHMBridge.exe manifest requests requireAdministrator so Windows
        # will auto-elevate it via UAC when the parent is not admin.
        # However, if the parent IS admin we launch normally (inherits perms).
        # If the parent is NOT admin and ShellExecute fails, we fall back to
        # a direct Popen (bridge will run without ring0 — sensors may be N/A).
        bridge_args = [path, f"--port={self.port}"]
        bridge_env = os.environ.copy()
        bridge_env["HARDWARETOAD_TOKEN"] = _BRIDGE_TOKEN
        launched = False
        try:
            if _is_admin():
                # Parent is admin → child inherits → no UAC prompt needed
                si, creationflags = self._windows_startup_info()
                self._bridge_proc = subprocess.Popen(
                    bridge_args,
                    stdout=subprocess.DEVNULL,
                    stderr=subprocess.DEVNULL,
                    startupinfo=si,
                    creationflags=creationflags,
                    env=bridge_env,
                )
                launched = True
            else:
                # Parent is NOT admin → use ShellExecute RunAs so UAC fires
                launched = self._launch_bridge_elevated(path)
                if launched:
                    # Bridge is already ready — skip the ready-wait below
                    return self._wait_for_sensor_data()
        except Exception:
            pass

        if not launched:
            # Last resort: plain Popen (ring0 may fail but app stays alive)
            try:
                si, creationflags = self._windows_startup_info()
                self._bridge_proc = subprocess.Popen(
                    bridge_args,
                    stdout=subprocess.DEVNULL,
                    stderr=subprocess.DEVNULL,
                    startupinfo=si,
                    creationflags=creationflags,
                    env=bridge_env,
                )
            except Exception:
                return False

        # ── Wait for /ready ───────────────────────────────────────────────────
        for _ in range(30):
            time.sleep(0.5)
            try:
                r = self._make_request("/ready", timeout=1)
                if r.read().decode() == "true":
                    break
            except Exception:
                pass

        return self._wait_for_sensor_data()

    def _wait_for_sensor_data(self) -> bool:
        """Poll /sensors until we have CPU temp data or timeout (15 s)."""
        for attempt in range(30):
            time.sleep(0.5)
            try:
                r = self._make_request("/sensors", timeout=2)
                data = json.loads(r.read())
                has_cpu_temps = any(
                    "cpu" in k.lower() and
                    any(s.get("Type", "").lower() == "temperature" for s in v)
                    for k, v in data.items()
                )
                if len(data) > 2 and has_cpu_temps:
                    with self._lock:
                        self._bridge_data = data
                    return True
                elif len(data) > 2 and attempt >= 20:
                    with self._lock:
                        self._bridge_data = data
                    return True
            except Exception:
                pass
        return True

    # ── Background sampler ────────────────────────────────────────────────────
    # All bridge HTTP traffic happens here, off the Tk thread, on a fixed 1 Hz
    # clock. The UI only ever reads the cached results, so a slow or dead
    # bridge can never freeze the window, and min/max/avg statistics include
    # every sample (like HWiNFO), not only those taken while a window is open.
    @property
    def sampling(self) -> bool:
        return self._sampler_thread is not None and self._sampler_thread.is_alive()

    def start_sampler(self, interval: float = SAMPLE_INTERVAL):
        if self.sampling:
            return
        self._sampler_stop.clear()
        self._sampler_thread = threading.Thread(
            target=self._sampler_loop, args=(interval,), daemon=True,
            name="BridgeSampler")
        self._sampler_thread.start()

    def stop_sampler(self):
        self._sampler_stop.set()

    def _get_json(self, path, timeout=2):
        r = self._make_request(path, timeout=timeout)
        return json.loads(r.read())

    def _sampler_loop(self, interval):
        tick = 0
        next_t = time.monotonic()
        while not self._sampler_stop.is_set():
            try:
                data = self._get_json("/sensors")
                if isinstance(data, dict) and data:
                    with self._lock:
                        self._bridge_data = data
                        self._last_ok = time.monotonic()
                        self._sample_count += 1
                    self._update_stats(data)
            except Exception:
                pass

            try:
                r = self._make_request("/cpu-temp", timeout=1)
                val = r.read().decode().strip()
                self._cached_cpu_temp = float(val) if val != "null" else None
            except Exception:
                pass

            try:
                mobo = self._get_json("/mobo")
                if isinstance(mobo, dict):
                    self._cached_mobo = mobo
            except Exception:
                pass

            if not self._cached_status and tick % 5 == 0:
                try:
                    st = self._get_json("/status", timeout=1)
                    if isinstance(st, dict):
                        self._cached_status = st
                except Exception:
                    pass

            if tick % 10 == 0:   # timings are static — every 10 s is plenty
                try:
                    t = self._get_json("/timings", timeout=1)
                    self._cached_timings = t if isinstance(t, dict) else {}
                except Exception:
                    pass

            tick += 1
            next_t += interval
            delay = next_t - time.monotonic()
            if delay < 0:          # fell behind (bridge slow) — resync clock
                next_t = time.monotonic()
                delay = 0.05
            self._sampler_stop.wait(delay)

    def _update_stats(self, data):
        with self._lock:
            stats = self._stats
            for hw_key, sensors in data.items():
                for uid, s in zip(sensor_uid_list(hw_key, sensors), sensors):
                    v = s.get("Value")
                    if not is_sane(v, s.get("Type", "")):
                        continue
                    st = stats.get(uid)
                    if st is None:
                        stats[uid] = [v, v, v, 1]
                    else:
                        if v < st[0]: st[0] = v
                        if v > st[1]: st[1] = v
                        st[2] += v
                        st[3] += 1

    def get_sensor_stats(self):
        """Return {uid: (min, max, avg, count)} for every sensor seen."""
        with self._lock:
            return {uid: (st[0], st[1], st[2] / st[3], st[3])
                    for uid, st in self._stats.items()}

    def reset_stats(self):
        with self._lock:
            self._stats = {}
            self._stats_since = time.time()

    @property
    def stats_since(self) -> float:
        return self._stats_since

    @property
    def sample_count(self) -> int:
        return self._sample_count

    def is_fresh(self) -> bool:
        return (time.monotonic() - self._last_ok) < _STALE_AFTER

    def stop(self):
        self.stop_sampler()
        if self._bridge_proc:
            try:
                self._bridge_proc.terminate()
            except Exception:
                pass

    def _fetch_once(self):
        try:
            r = self._make_request("/sensors", timeout=2)
            data = json.loads(r.read())
            with self._lock:
                self._bridge_data = data
            return True
        except Exception:
            return False

    def fetch(self):
        """True if fresh sensor data is available.

        With the background sampler running this never blocks — it just
        reports whether the cached snapshot is recent.
        """
        if self.sampling:
            return bool(self._bridge_data) and self.is_fresh()
        return self._fetch_once()

    def get_data_snapshot(self):
        """Return a thread-safe shallow copy of the full data dict."""
        with self._lock:
            return dict(self._bridge_data)

    def get_sensor_snapshot(self, key):
        """Return a thread-safe copy of the sensor list for key."""
        with self._lock:
            return list(self._bridge_data.get(key, []))

    def find_all_sensors(self, hw_type, name_keyword, sensor_type):
        results = []
        for key, sensors in self.get_data_snapshot().items():
            if hw_type.lower() not in key.lower():
                continue
            for s in sensors:
                if s["Type"].lower() != sensor_type.lower():
                    continue
                if name_keyword.lower() in s["Name"].lower():
                    results.append((s["Name"], s["Value"]))
        return results

    def find_all_fans(self):
        """Search every hardware key for Fan sensors (RPM only).

        Only returns Type=Fan sensors — Control sensors report duty cycle %
        not RPM and must not be mixed in.
        Returns list of (name, rpm_value).
        """
        seen    = set()
        results = []

        for key, sensors in self._bridge_data.items():
            for s in sensors:
                if s["Type"].lower() != "fan":
                    continue
                uid = (key, s["Name"])
                if uid in seen:
                    continue
                seen.add(uid)
                val = s["Value"]
                if val is not None:
                    results.append((s["Name"], val))

        if not results:
            try:
                import psutil
                psutil_fans = psutil.sensors_fans()
                if psutil_fans:
                    fb = []
                    for controller, entries in psutil_fans.items():
                        for entry in entries:
                            if entry.current > 0:
                                label = f"{controller} {entry.label}".strip()
                                fb.append((label, entry.current))
                    if fb:
                        return fb
            except Exception:
                pass

        return results

    def get_gpu_keys(self):
        with self._lock:
            keys = list(self._bridge_data.keys())
        return sorted(
            [k for k in keys if "gpu" in k.lower()],
            key=lambda k: (0 if "intel" in k.lower() else 1),
        )

    @staticmethod
    def sensor_value_in(sensors, name_kws, stype):
        for s in sensors:
            if s["Type"].lower() != stype.lower():
                continue
            for kw in name_kws:
                if kw.lower() in s["Name"].lower():
                    return s["Value"]
        return None

    def get_cpu_temp(self):
        """CPU temp — cached by the sampler, or fetched from /cpu-temp."""
        if self.sampling:
            if self._cached_cpu_temp is not None:
                return self._cached_cpu_temp
        else:
            try:
                r = self._make_request("/cpu-temp", timeout=1)
                val = r.read().decode().strip()
                if val != "null":
                    return float(val)
            except Exception:
                pass
        for key, sensors in self.get_data_snapshot().items():
            if "cpu" not in key.lower():
                continue
            v = self.sensor_value_in(
                sensors,
                ["CPU Package", "Package", "Core Max", "Core Average",
                 "Core #0", "Core #1", "Core"],
                "Temperature",
            )
            if v is not None:
                return v
        return None

    def get_memory_timings(self):
        """Fetch real AMD memory timings from LHMBridge /timings endpoint."""
        if self.sampling:
            t = self._cached_timings
            return t if isinstance(t, dict) and t else {}
        try:
            r = self._make_request("/timings", timeout=1)
            data = json.loads(r.read())
            return data if isinstance(data, dict) and data else {}
        except Exception:
            return {}

    def pawnio_missing(self) -> bool:
        """True only when the bridge positively reported PawnIO as absent."""
        return self._cached_status.get("pawnio_installed") is False

    def diagnose_na(self, sensor_type, hw_hint=""):
        """Return a short reason string for why a sensor shows N/A."""
        data = self.get_data_snapshot()

        if data and self.pawnio_missing() and sensor_type in ("cpu_temp", "fan"):
            # LHM 0.9.5+ reads CPU/SuperIO sensors only through PawnIO
            return ("PawnIO driver not installed — install it from pawnio.eu "
                    "to enable CPU temperature and fan sensors")

        if not data:
            try:
                self._make_request("/ready", timeout=1)
                return "Bridge running but no data yet — still initializing"
            except Exception:
                return "LHMBridge not running or not accessible"

        if sensor_type == "cpu_temp":
            cpu_keys = [k for k in data if "cpu" in k.lower()]
            if not cpu_keys:
                return "No CPU hardware detected by LHM (try running as Administrator)"
            for key in cpu_keys:
                temps = [s for s in data[key] if s["Type"].lower() == "temperature"]
                if not temps:
                    return f"CPU found ({key}) but no temperature sensors — driver conflict or insufficient permissions"
                valid = [s for s in temps if s["Value"] and 10 <= s["Value"] <= 105]
                if not valid:
                    return f"CPU temps found but all out of range: {[s['Value'] for s in temps]}"
                return f"Sensor found but not matched — available: {[s['Name'] for s in valid]}"
            return "CPU key exists but empty"

        elif sensor_type == "disk":
            storage_keys = [k for k in data if "storage" in k.lower()]
            if not storage_keys:
                return "No storage hardware detected by LHM (try running as Administrator)"
            return f"Storage detected ({len(storage_keys)} drives) but health/temp sensors missing"

        elif sensor_type == "fan":
            fan_sensors = []
            for sensors in data.values():
                fan_sensors += [s for s in sensors if s["Type"].lower() in ("fan", "control")]
            if not fan_sensors:
                return "No fan sensors found — motherboard may not support fan monitoring"
            return f"{len(fan_sensors)} fan sensors found but all read 0 RPM"

        return "Unknown — check Raw Sensors window for details"

    def get_primary_gpu_temp(self):
        for key in self.get_gpu_keys():
            sensors = self.get_sensor_snapshot(key)
            v = self.sensor_value_in(sensors, ["GPU Core", "Core"], "Temperature")
            if v is not None:
                return v
        return None

    def get_mobo_sensors(self):
        """Fetch motherboard SuperIO sensors from LHMBridge /mobo endpoint."""
        if self.sampling:
            return self._cached_mobo if isinstance(self._cached_mobo, dict) else {}
        try:
            r = self._make_request("/mobo", timeout=2)
            data = json.loads(r.read())
            return data if isinstance(data, dict) else {}
        except Exception:
            return {}
