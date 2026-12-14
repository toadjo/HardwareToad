// LHMBridge.cs — Sensor bridge with real AMD memory timing support
// HardwareToad v0.7.5 Beta
// Uses LibreHardwareMonitor for all sensors + ZenStates-Core for AMD UMC timings
// Run as Administrator (required for ring0 access)
// Pass --debug to enable verbose sensor diagnostic logging

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Text.Json;
using System.Threading;
using LibreHardwareMonitor.Hardware;

class LHMBridge
{
    static Computer?   computer;
    static bool        ready            = false;
    static bool        debugMode        = false;
    static string      _authToken       = "";          // shared secret set via --token=
    static string      _cachedJson      = "{}";
    static string      _cachedCpuTemp   = "null";
    static string      _cachedTimings   = "{}";
    static string      _cachedMobo      = "{}";
    static string      _cachedDebug     = "{}";
    static readonly object _cacheLock   = new();
    const int          PollIntervalMs   = 1000;

    // ── Debug log — circular buffer, thread-safe ──────────────────────────────
    static readonly List<string> _debugLog = new();
    static void DbgLog(string msg)
    {
        if (!debugMode) return;
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] {msg}";
        Console.WriteLine(line);
        lock (_debugLog)
        {
            _debugLog.Add(line);
            if (_debugLog.Count > 1000) _debugLog.RemoveAt(0);
        }
    }
    static List<string> GetDebugLogTail(int n)
    {
        lock (_debugLog)
        {
            int start = Math.Max(0, _debugLog.Count - n);
            return _debugLog.Skip(start).ToList();
        }
    }

    static void Main(string[] args)
    {
        int port = 8086;
        foreach (var a in args)
        {
            if (a.StartsWith("--port=") && int.TryParse(a[7..], out int p))
                port = p;
            if (a == "--debug")
                debugMode = true;
        }

        // Read auth token from environment (not CLI — CLI args are visible to all local processes)
        _authToken = Environment.GetEnvironmentVariable("HARDWARETOAD_TOKEN") ?? "";
        if (string.IsNullOrEmpty(_authToken))
        {
            // Fallback: read from temp file (used by elevated ShellExecute launch)
            foreach (var a in args)
                if (a.StartsWith("--token-file="))
                {
                    string tokenPath = a[13..].Trim('"');
                    try
                    {
                        _authToken = File.ReadAllText(tokenPath).Trim();
                        File.Delete(tokenPath);  // one-time read, then destroy
                        DbgLog($"Token loaded from file and deleted: {tokenPath}");
                    }
                    catch (Exception ex)
                    {
                        DbgLog($"Failed to read token file: {ex.Message}");
                    }
                }
        }
        if (string.IsNullOrEmpty(_authToken))
        {
            // Last fallback: --token= for backward compat / dev mode
            foreach (var a in args)
                if (a.StartsWith("--token="))
                    _authToken = a[8..];
        }

        if (string.IsNullOrEmpty(_authToken))
            Console.Error.WriteLine("WARNING: No --token provided — all requests will be accepted (dev mode).");

        if (debugMode)
            Console.WriteLine("=== LHMBridge DEBUG MODE ===");

        // ── Check admin rights ────────────────────────────────────────────────
        bool isAdmin = false;
        try
        {
            var identity  = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            isAdmin = principal.IsInRole(
                System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { }
        DbgLog($"Running as Administrator: {isAdmin}");
        if (!isAdmin)
            Console.Error.WriteLine("WARNING: Not running as Administrator — ring0 sensors may be unavailable.");

        // ── PawnIO driver (LHM 0.9.5+ low-level access) ───────────────────────
        // Without it LHM still loads, but CPU temps/clocks/power, SuperIO
        // (motherboard temps, voltages, fans) and RAM timings are unavailable.
        bool pawnIoInstalled = false;
        string pawnIoVersion = "";
        try
        {
            pawnIoInstalled = LibreHardwareMonitor.PawnIo.PawnIo.IsInstalled;
            pawnIoVersion   = LibreHardwareMonitor.PawnIo.PawnIo.Version?.ToString() ?? "";
        }
        catch { }
        DbgLog($"PawnIO installed: {pawnIoInstalled} {pawnIoVersion}");
        if (!pawnIoInstalled)
            Console.Error.WriteLine("WARNING: PawnIO driver not installed — CPU, motherboard and fan sensors will be unavailable.");
        string statusJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["is_admin"]         = isAdmin,
            ["pawnio_installed"] = pawnIoInstalled,
            ["pawnio_version"]   = pawnIoVersion,
            ["lhm_version"]      = typeof(Computer).Assembly.GetName().Version?.ToString() ?? "",
        });

        // ── Init LHM ──────────────────────────────────────────────────────────
        var initThread = new Thread(() =>
        {
            DbgLog("initThread started.");
            try
            {
                DbgLog("Opening Computer (full config)...");
                computer = new Computer
                {
                    IsCpuEnabled         = true,
                    IsGpuEnabled         = true,
                    IsMemoryEnabled      = true,
                    IsMotherboardEnabled = true,
                    IsStorageEnabled     = true,
                    IsNetworkEnabled     = false,
                };
                computer.Open();
                DbgLog($"computer.Open() succeeded. Hardware count: {computer.Hardware.Count}");
                foreach (var hw in computer.Hardware)
                {
                    DbgLog($"  HW: [{hw.HardwareType}] {hw.Name}");
                    foreach (var sub in hw.SubHardware)
                        DbgLog($"    SubHW: [{sub.HardwareType}] {sub.Name}");
                }
                ready = true;
                Console.WriteLine("LHM initialized.");
            }
            catch (Exception ex)
            {
                DbgLog($"Full init FAILED: {ex.GetType().Name}: {ex.Message}");
                Console.Error.WriteLine($"LHM init error: {ex.Message}");
                try
                {
                    DbgLog("Retrying with minimal config (no storage)...");
                    computer = new Computer
                    {
                        IsCpuEnabled = true, IsGpuEnabled = true,
                        IsMemoryEnabled = true, IsMotherboardEnabled = true,
                        IsStorageEnabled = false, IsNetworkEnabled = false,
                    };
                    computer.Open();
                    DbgLog($"Minimal init succeeded. Hardware count: {computer.Hardware.Count}");
                    foreach (var hw in computer.Hardware)
                        DbgLog($"  HW: [{hw.HardwareType}] {hw.Name}");
                    ready = true;
                    Console.WriteLine("LHM initialized (minimal).");
                }
                catch (Exception ex2)
                {
                    DbgLog($"Minimal init ALSO FAILED: {ex2.GetType().Name}: {ex2.Message}");
                    Console.Error.WriteLine($"LHM minimal init error: {ex2.Message}");
                }
            }
        });
        initThread.IsBackground = true;
        initThread.Start();

        // ── Poll loop ─────────────────────────────────────────────────────────
        var pollThread = new Thread(() =>
        {
            int tick = 0;
            Thread? stuckUpdate = null;   // update thread that overran its timeout
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                long tickStart = clock.ElapsedMilliseconds;
                try
                {
                    // Never run two hw.Update() passes at once — if the last one hung
                    // (e.g. a slow storage/SMBus read), wait for it before starting another.
                    if (stuckUpdate != null && stuckUpdate.IsAlive)
                    {
                        DbgLog("Previous hardware update still running — skipping tick");
                    }
                    else if (ready && computer != null)
                    {
                        stuckUpdate = null;
                        var result  = new Dictionary<string, List<SensorEntry>>();
                        float? cpuTemp = null;

                        var updateThread = new Thread(() =>
                        {
                            try
                            {
                                foreach (var hw in computer.Hardware)
                                {
                                    try { hw.Update(); } catch (Exception ex) {
                                        DbgLog($"hw.Update() FAILED [{hw.HardwareType}] {hw.Name}: {ex.Message}");
                                    }
                                    foreach (var sub in hw.SubHardware)
                                        try { sub.Update(); } catch (Exception ex) {
                                            DbgLog($"sub.Update() FAILED {sub.Name}: {ex.Message}");
                                        }
                                    CollectSensors(hw, result);

                                    if (hw.HardwareType == HardwareType.Cpu)
                                    {
                                        cpuTemp = GetCpuTempFromHardware(hw);
                                        if (debugMode && tick == 0)
                                        {
                                            DbgLog($"CPU [{hw.Name}] — {hw.Sensors.Length} sensors:");
                                            foreach (var s in hw.Sensors)
                                                DbgLog($"  [{s.SensorType}] \"{s.Name}\" = {(s.Value.HasValue ? s.Value.Value.ToString("F1") : "null")}");
                                            DbgLog(cpuTemp == null
                                                ? "  >> GetCpuTempFromHardware returned NULL"
                                                : $"  >> Selected CPU temp: {cpuTemp:F1}°C");
                                        }
                                    }
                                    else if (debugMode && tick == 0)
                                    {
                                        DbgLog($"[{hw.HardwareType}] {hw.Name} — {hw.Sensors.Length} sensors");
                                        foreach (var s in hw.Sensors.Where(s => s.Value.HasValue))
                                            DbgLog($"  [{s.SensorType}] \"{s.Name}\" = {s.Value!.Value:F1}");
                                        foreach (var sub in hw.SubHardware)
                                        {
                                            DbgLog($"  SubHW [{sub.HardwareType}] {sub.Name} — {sub.Sensors.Length} sensors");
                                            foreach (var s in sub.Sensors.Where(s => s.Value.HasValue))
                                                DbgLog($"    [{s.SensorType}] \"{s.Name}\" = {s.Value!.Value:F1}");
                                        }
                                    }
                                }

                                // Fallback: SuperIO for CPU temp
                                if (cpuTemp == null)
                                {
                                    DbgLog("CPU temp null — trying SuperIO fallback...");
                                    foreach (var hw in computer.Hardware)
                                    {
                                        if (hw.HardwareType != HardwareType.Motherboard) continue;
                                        foreach (var sub in hw.SubHardware)
                                        {
                                            var t = GetCpuTempFromSuperIO(sub);
                                            if (t != null)
                                            {
                                                cpuTemp = t;
                                                DbgLog($"  SuperIO [{sub.Name}] found CPU temp: {t:F1}°C");
                                                break;
                                            }
                                            else DbgLog($"  SuperIO [{sub.Name}] — no CPU temp");
                                        }
                                        if (cpuTemp != null) break;
                                    }
                                    if (cpuTemp == null)
                                        DbgLog("  SuperIO fallback also null — CPU temp will be N/A");
                                }
                            }
                            catch (Exception ex)
                            {
                                DbgLog($"updateThread EXCEPTION: {ex.GetType().Name}: {ex.Message}");
                            }
                        });
                        updateThread.IsBackground = true;
                        updateThread.Start();
                        bool completed = updateThread.Join(TimeSpan.FromSeconds(5));
                        if (!completed)
                        {
                            // The thread is still writing into `result` — publishing it
                            // now would race. Keep the previous snapshot this tick.
                            stuckUpdate = updateThread;
                            DbgLog("Hardware update exceeded 5s — keeping previous snapshot");
                        }

                        // AMD memory timings — read every 10 ticks (20s) since static
                        string timingsJson = _cachedTimings;
                        if (tick % 10 == 0)
                        {
                            var timings = AmdMemoryTimings.Read();
                            timingsJson = JsonSerializer.Serialize(timings ?? new Dictionary<string, object>());
                        }

                        if (completed && result.Count > 0)
                        {
                            var json = JsonSerializer.Serialize(result);
                            var cpuTempStr = cpuTemp.HasValue
                                ? cpuTemp.Value.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)
                                : "null";

                            // ── Motherboard sensors ───────────────────────────────────
                            // Collect SuperIO sub-hardware sensors (temps, voltages, fans)
                            var moboData = new Dictionary<string, object>();
                            foreach (var hw in computer.Hardware)
                            {
                                if (hw.HardwareType != HardwareType.Motherboard) continue;
                                moboData["name"] = hw.Name;
                                var temps_list    = new List<object>();
                                var voltages_list = new List<object>();
                                var fans_list     = new List<object>();
                                foreach (var sub in hw.SubHardware)
                                {
                                    foreach (var s in sub.Sensors)
                                    {
                                        if (s.Value == null || !s.Value.HasValue || !float.IsFinite(s.Value.Value)) continue;
                                        var entry = new { name = s.Name, value = (float)s.Value };
                                        switch (s.SensorType)
                                        {
                                            case SensorType.Temperature:
                                                if (s.Value > 0 && s.Value < 120) temps_list.Add(entry);
                                                break;
                                            case SensorType.Voltage:
                                                if (s.Value > 0 && s.Value < 30) voltages_list.Add(entry);
                                                break;
                                            case SensorType.Fan:
                                                if (s.Value >= 0) fans_list.Add(entry);
                                                break;
                                        }
                                    }
                                }
                                moboData["temperatures"] = temps_list;
                                moboData["voltages"]     = voltages_list;
                                moboData["fans"]         = fans_list;
                                break; // only first motherboard
                            }

                            // ── Build /debug snapshot ─────────────────────────────────
                            var debugData = new Dictionary<string, object>
                            {
                                ["is_admin"]   = isAdmin,
                                ["pawnio_installed"] = pawnIoInstalled,
                                ["pawnio_version"]   = pawnIoVersion,
                                ["debug_mode"] = debugMode,
                                ["tick"]       = tick,
                                ["hw_count"]   = computer.Hardware.Count,
                                ["cpu_temp"]   = cpuTemp.HasValue ? (object)cpuTemp.Value : "null",
                                ["hardware"]   = BuildDebugHardwareReport(computer),
                                ["log_tail"]   = GetDebugLogTail(50),
                            };

                            lock (_cacheLock)
                            {
                                _cachedJson    = json;
                                _cachedCpuTemp = cpuTempStr;
                                _cachedTimings = timingsJson;
                                _cachedMobo    = JsonSerializer.Serialize(moboData);
                                _cachedDebug   = JsonSerializer.Serialize(debugData);
                            }
                            Console.WriteLine($"Poll {tick}: {result.Count} hw entries, CPU={cpuTempStr}°C");
                        }
                        tick++;
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Poll loop error: {ex.GetType().Name}: {ex.Message}");
                    DbgLog($"Poll loop EXCEPTION: {ex}");
                }
                // Fixed 1000 ms sampling cadence (HWiNFO/GPU-Z style): sleep only
                // for whatever is left of the interval after the update work.
                long elapsed = clock.ElapsedMilliseconds - tickStart;
                Thread.Sleep((int)Math.Max(100, PollIntervalMs - elapsed));
            }
        });
        pollThread.IsBackground = true;
        pollThread.Start();

        // ── HTTP server ───────────────────────────────────────────────────────
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        try { listener.Start(); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to start listener: {ex.Message}");
            Environment.Exit(1);
        }
        Console.WriteLine($"LHMBridge running on http://127.0.0.1:{port}/");

        while (true)
        {
            try
            {
                var ctx = listener.GetContext();
                var req = ctx.Request;
                var res = ctx.Response;

                // ── Token auth — reject if token is set and header doesn't match ──
                if (!string.IsNullOrEmpty(_authToken))
                {
                    string? incoming = req.Headers["X-HardwareToad-Token"];
                    if (incoming != _authToken)
                    {
                        res.StatusCode = 403;
                        res.ContentLength64 = 0;
                        res.OutputStream.Close();
                        continue;
                    }
                }

                // ── Restrict CORS to localhost only ───────────────────────────────
                string? origin = req.Headers["Origin"];
                if (origin != null && (origin.StartsWith("http://127.0.0.1") || origin.StartsWith("http://localhost")))
                    res.Headers.Add("Access-Control-Allow-Origin", origin);

                string path = req.Url?.AbsolutePath ?? "";
                string pathAndQuery = req.Url?.PathAndQuery ?? path;
                byte[] buf;

                if (path == "/sensors")
                {
                    string json; lock (_cacheLock) { json = _cachedJson; }
                    buf = Encoding.UTF8.GetBytes(json);
                    res.ContentType = "application/json";
                }
                else if (path == "/cpu-temp")
                {
                    string t; lock (_cacheLock) { t = _cachedCpuTemp; }
                    buf = Encoding.UTF8.GetBytes(t);
                    res.ContentType = "text/plain";
                }
                else if (path == "/timings")
                {
                    string t; lock (_cacheLock) { t = _cachedTimings; }
                    buf = Encoding.UTF8.GetBytes(t);
                    res.ContentType = "application/json";
                }
                else if (path == "/mobo")
                {
                    string m; lock (_cacheLock) { m = _cachedMobo; }
                    buf = Encoding.UTF8.GetBytes(m);
                    res.ContentType = "application/json";
                }
                else if (path == "/status")
                {
                    buf = Encoding.UTF8.GetBytes(statusJson);
                    res.ContentType = "application/json";
                }
                else if (path == "/ready")
                {
                    buf = Encoding.UTF8.GetBytes(ready ? "true" : "false");
                    res.ContentType = "text/plain";
                }
                else if (path == "/debug")
                {
                    string dbg;
                    lock (_cacheLock) { dbg = _cachedDebug; }
                    if (dbg == "{}")
                    {
                        var preDebug = new Dictionary<string, object>
                        {
                            ["is_admin"]   = isAdmin,
                            ["debug_mode"] = debugMode,
                            ["lhm_ready"]  = ready,
                            ["tick"]       = -1,
                            ["log_tail"]   = GetDebugLogTail(50),
                            ["note"]       = ready
                                ? "LHM ready but first poll not done yet — wait 2s and retry"
                                : "LHM still initializing — retry in a few seconds",
                        };
                        dbg = JsonSerializer.Serialize(preDebug);
                    }
                    buf = Encoding.UTF8.GetBytes(dbg);
                    res.ContentType = "application/json";
                }
                else if (path.StartsWith("/ram/"))
                {
                    string action = pathAndQuery[5..];
                    string result = RamTester.HandleCommand(action);
                    buf = Encoding.UTF8.GetBytes(result);
                    res.ContentType = "application/json";
                }
                else if (path.StartsWith("/stress/"))
                {
                    string action = pathAndQuery[8..];
                    string result = StressBurner.HandleCommand(action);
                    buf = Encoding.UTF8.GetBytes(result);
                    res.ContentType = "application/json";
                }
                else if (path == "/timing-debug")
                {
                    var sb2 = new System.Text.StringBuilder();
                    sb2.AppendLine("SMN Register Dump");
                    if (!AmdSmn.Available)
                        sb2.AppendLine($"SMN unavailable: {AmdSmn.Status}");
                    // Zen4 (Raphael/Genoa) uses different UMC base than Zen3
                    uint[] bases = {
                        0x00050000, 0x00150000,  // Zen2/3 CH0, CH1
                        0x00500000, 0x01500000,  // Zen4 CH0, CH1
                        0x00058000, 0x00158000,  // Alternative offsets
                    };
                    foreach (var b in bases)
                    {
                        sb2.AppendLine($"\n--- Base 0x{b:X8} ---");
                        for (uint off = 0x00; off <= 0x50; off += 4)
                        {
                            if (!AmdSmn.TryRead(b + off, out uint v)) continue;
                            if (v != 0 && v != 0xFFFFFFFF)
                                sb2.AppendLine($"  +0x{off:X3} = 0x{v:X8} = {v}");
                        }
                        // Also check timing region
                        for (uint off = 0x200; off <= 0x240; off += 4)
                        {
                            if (!AmdSmn.TryRead(b + off, out uint v)) continue;
                            if (v != 0 && v != 0xFFFFFFFF)
                                sb2.AppendLine($"  +0x{off:X3} = 0x{v:X8} = {v}");
                        }
                    }
                    buf = Encoding.UTF8.GetBytes(sb2.ToString());
                    res.ContentType = "text/plain";
                }
                else
                {
                    res.StatusCode = 404;
                    buf = Array.Empty<byte>();
                }

                res.ContentLength64 = buf.Length;
                res.OutputStream.Write(buf);
                res.OutputStream.Close();
            }
            catch { }
        }
    }

    // ── Debug helpers ─────────────────────────────────────────────────────────
    static List<object> BuildDebugHardwareReport(Computer comp)
    {
        var report = new List<object>();
        try
        {
            foreach (var hw in comp.Hardware)
            {
                var sensors = hw.Sensors.Select(s => new
                {
                    name  = s.Name,
                    type  = s.SensorType.ToString(),
                    value = s.Value.HasValue && float.IsFinite(s.Value.Value) ? (float?)s.Value.Value : null,
                    note  = GetSensorNote(s),
                }).ToList();

                var subList = hw.SubHardware.Select(sub => new
                {
                    name     = sub.Name,
                    type     = sub.HardwareType.ToString(),
                    sensors  = sub.Sensors.Select(s => new
                    {
                        name  = s.Name,
                        type  = s.SensorType.ToString(),
                        value = s.Value.HasValue && float.IsFinite(s.Value.Value) ? (float?)s.Value.Value : null,
                        note  = GetSensorNote(s),
                    }).ToList(),
                }).ToList();

                report.Add(new
                {
                    name         = hw.Name,
                    type         = hw.HardwareType.ToString(),
                    sensor_count = hw.Sensors.Length,
                    sensors,
                    sub_hardware = subList,
                });
            }
        }
        catch (Exception ex) { report.Add(new { error = ex.Message }); }
        return report;
    }

    static string GetSensorNote(ISensor s)
    {
        if (!s.Value.HasValue)  return "no value (null)";
        if (!float.IsFinite(s.Value.Value)) return "excluded: NaN/Infinity";
        if (s.SensorType == SensorType.Temperature)
        {
            if (s.Value <= 0)   return "excluded: value <= 0 (uninitialized)";
            if (s.Value > 115)  return "excluded: value > 115°C (out of range)";
        }
        return "ok";
    }

    // ── CPU temp helpers ──────────────────────────────────────────────────────
    // AMD Tctl/Tdie can legitimately reach 95°C+ on Zen3/Zen4 under load.
    // Some boards also report Tctl offset values up to 110°C.
    // The old 105°C cap was rejecting valid readings on hot AMD systems.
    // We use >= 1 (not >= 10) to catch cold-boot readings, but still exclude 0.
    static float? GetCpuTempFromHardware(IHardware hw)
    {
        // Two passes: first try the "good" range, fall back to wider range
        // This ensures we never return null just because the CPU is very hot
        var temps = hw.Sensors
            .Where(s => s.SensorType == SensorType.Temperature && s.Value.HasValue)
            .Where(s => s.Value > 0 && s.Value <= 115)   // > 0 excludes uninit, 115 covers AMD Tctl
            .ToList();

        if (!temps.Any())
        {
            // Last resort: any non-zero temp sensor (handles exotic boards)
            temps = hw.Sensors
                .Where(s => s.SensorType == SensorType.Temperature
                         && s.Value.HasValue && s.Value > 0)
                .ToList();
        }

        if (!temps.Any()) return null;

        // Priority list — most reliable sensor first
        // Tctl/Tdie is the canonical AMD sensor (includes offset correction in LHM)
        // CPU Package is the canonical Intel sensor
        string[] priority = {
            "CPU Package", "Package",
            "Core Max", "Core Average",
            "IA Cores Temperature",
            "Tctl/Tdie", "Tdie", "Tctl",
            "CPU CCD1", "CPU CCD2", "CPU CCD",
            "Core #0", "Core #1", "Core #2", "Core #3"
        };
        foreach (var name in priority)
        {
            var m = temps.FirstOrDefault(s =>
                s.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                s.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase));
            if (m != null) return m.Value;
        }
        // Fallback: highest temp (most conservative — better to show hot than N/A)
        return temps.Max(s => s.Value);
    }

    static float? GetCpuTempFromSuperIO(IHardware sub)
    {
        var temps = sub.Sensors
            .Where(s => s.SensorType == SensorType.Temperature && s.Value.HasValue)
            .Where(s => s.Value >= 20 && s.Value <= 100)
            .ToList();
        if (!temps.Any()) return null;
        var named = temps.FirstOrDefault(s =>
            s.Name.IndexOf("CPU", StringComparison.OrdinalIgnoreCase) >= 0);
        return named?.Value ?? temps.Max(s => s.Value);
    }

    // ── Sensor collection ─────────────────────────────────────────────────────
    static void CollectSensors(IHardware hw, Dictionary<string, List<SensorEntry>> result)
    {
        var key = $"{hw.HardwareType}|{CleanHardwareName(hw.Name)}";
        if (!result.ContainsKey(key))
            result[key] = new List<SensorEntry>();

        foreach (var s in hw.Sensors)
        {
            if (s.Value == null) continue;
            // NaN / ±Infinity can't be serialized to JSON — one bad sensor used to
            // make the whole snapshot fail, leaving /sensors empty forever.
            if (!float.IsFinite(s.Value.Value)) continue;
            // Skip clearly invalid temperature readings (0°C = uninitialized sensor)
            if (s.SensorType == SensorType.Temperature && s.Value <= 0) continue;
            result[key].Add(new SensorEntry
            {
                Name  = s.Name,
                Type  = s.SensorType.ToString(),
                Value = (float)s.Value
            });
        }
        foreach (var sub in hw.SubHardware)
            CollectSensors(sub, result);
    }

    // Some DIMMs return garbage SPD part-number bytes (NULs, control chars),
    // e.g. "Kingston - KF560C40\0\0\0?\u0001?... (#1)". Cut at the first
    // control character and keep LHM's " (#n)" slot suffix.
    static string CleanHardwareName(string name)
    {
        if (string.IsNullOrEmpty(name) || !name.Any(char.IsControl)) return name;
        string suffix = "";
        var m = System.Text.RegularExpressions.Regex.Match(name, @"\s\(#\d+\)$");
        if (m.Success) suffix = m.Value;
        int cut = name.IndexOf(name.First(char.IsControl));
        string head = name[..cut].TrimEnd(' ', '-', '?');
        return head + suffix;
    }

    record SensorEntry
    {
        public string Name  { get; init; } = "";
        public string Type  { get; init; } = "";
        public float  Value { get; init; }
    }
}

// ── AMD Memory Timing Reader ──────────────────────────────────────────────────
// Reads real running timings from AMD UMC registers via SMN (System Management
// Network) using WMI AMD_ACPI interface — same method as ZenTimings.
// Falls back to PCI config SMN access if WMI not available.
// Supports Zen2 (Matisse), Zen3 (Vermeer/Cezanne), Zen4 (Raphael/Phoenix).
static class AmdMemoryTimings
{
    public static Dictionary<string, object>? Read()
    {
        try
        {
            // Try WMI AMD_ACPI method first (most reliable, no driver needed)
            var wmiResult = TryReadViaWmi();
            if (wmiResult != null) return wmiResult;

            // Fallback: direct SMN via PCI config (requires admin/ring0)
            return TryReadViaSMN();
        }
        catch
        {
            return null;
        }
    }

    // ── WMI method — AMD exposes UMC registers through AMD_ACPI WMI class ────
    static Dictionary<string, object>? TryReadViaWmi()
    {
        try
        {
            var scope = new System.Management.ManagementScope("\\\\.\\root\\wmi");
            scope.Connect();

            // Find AMD_ACPI WMI class
            using var searcher = new System.Management.ManagementObjectSearcher(
                scope, new System.Management.ObjectQuery(
                    "SELECT * FROM AMD_ACPI WHERE InstanceName LIKE '%ACPI%' OR InstanceName LIKE '%AMD%'"));

            foreach (System.Management.ManagementObject obj in searcher.Get())
            {
                try
                {
                    // Read UMC channel 0 timing registers via WMI BIOS interface
                    // Function 0x00010001 = Get APCB Config
                    var args = obj.GetMethodParameters("Evaluate");
                    if (args == null) continue;
                    args["MethodID"] = (uint)0x00010001;
                    args["InData"]   = new byte[4];
                    var result = obj.InvokeMethod("Evaluate", args, null);
                    if (result == null) continue;

                    var outData = (byte[]?)result["OutData"];
                    if (outData == null || outData.Length < 64) continue;

                    // Parse timings from APCB config buffer
                    // Offsets verified against ZenTimings source
                    uint cl    = BitConverter.ToUInt32(outData, 0x00) & 0xFF;
                    uint rcdrd = BitConverter.ToUInt32(outData, 0x04) & 0xFF;
                    uint rp    = BitConverter.ToUInt32(outData, 0x08) & 0xFF;
                    uint ras   = BitConverter.ToUInt32(outData, 0x0C) & 0xFF;

                    if (cl >= 8 && cl <= 100)
                    {
                        return new Dictionary<string, object>
                        {
                            ["tCL"]   = cl, ["tRCDRD"] = rcdrd,
                            ["tRP"]   = rp, ["tRAS"]   = ras,
                            ["source"] = "WMI"
                        };
                    }
                }
                catch { }
            }
        }
        catch { }
        return null;
    }

    // ── Direct SMN via PCI config ─────────────────────────────────────────────
    // AMD data fabric bus: bus=0, dev=0, fn=0 on most Ryzen platforms
    // SMN indirect access: write address to 0xB8, read data from 0xBC
    static Dictionary<string, object>? TryReadViaSMN()
    {
        try
        {
            // UMC base addresses for channel 0 (Zen2/3/4)
            uint[] umcBases = { 0x00050000, 0x00150000, 0x00250000, 0x00350000 };

            // Try to find which UMC base has valid data
            foreach (var umcBase in umcBases)
            {
                // Register layout (ZenStates-Core / ZenTimings, Zen2–Zen4):
                //   UMC+0x200: memory clock config (Zen4: MCLK MHz in [15:0])
                //   UMC+0x204: tCL[5:0] | tRAS[14:8] | tRCDRD[21:16] | tRCDWR[29:24]
                //   UMC+0x208: tRC[7:0] | tRP[21:16]
                // The old decoder read tCL from 0x200 and tRAS as 15 bits of 0x204,
                // which produced nonsense like 56-5-0-24606 on a CL30 DDR5 kit.
                uint reg200 = ReadSMN(umcBase + 0x200);
                uint reg204 = ReadSMN(umcBase + 0x204);
                uint reg208 = ReadSMN(umcBase + 0x208);

                uint cl     = (reg204 >>  0) & 0x3F;
                uint ras    = (reg204 >>  8) & 0x7F;
                uint rcdrd  = (reg204 >> 16) & 0x3F;
                uint rcdwr  = (reg204 >> 24) & 0x3F;
                uint rc     = (reg208 >>  0) & 0xFF;
                uint rp     = (reg208 >> 16) & 0x3F;

                // Plausibility: every primary timing must be in a real-world range,
                // and tRC ≈ tRAS + tRP. Anything else is a wrong base / no access.
                bool plausible =
                    cl >= 8 && cl <= 64 && rcdrd >= 8 && rcdrd <= 80 &&
                    rp >= 8 && rp <= 80 && ras >= 20 && ras <= 127 &&
                    rc >= ras && Math.Abs((int)rc - (int)(ras + rp)) <= 8;
                if (!plausible) continue;

                var result = new Dictionary<string, object>
                {
                    ["tCL"]    = cl,    ["tRCDRD"] = rcdrd,
                    ["tRCDWR"] = rcdwr, ["tRP"]    = rp,
                    ["tRAS"]   = ras,   ["tRC"]    = rc,
                    ["source"] = "SMN"
                };
                // Zen4 (DDR5) stores MCLK directly in MHz — report it when sane
                uint mclk = reg200 & 0xFFFF;
                if (mclk >= 1600 && mclk <= 5000)
                    result["MCLK"] = mclk;
                return result;
            }
        }
        catch { }
        return null;
    }

    // SMN read through LHM's PawnIO AMD family 17h+ module. The old path
    // poked PCI config 0xB8/0xBC through WinRing0, which LHM 0.9.5+ removed.
    static uint ReadSMN(uint addr)
    {
        if (!AmdSmn.TryRead(addr, out uint data))
            throw new InvalidOperationException(AmdSmn.Status);
        return data;
    }
}

// ── CPU Stress Burner ─────────────────────────────────────────────────────────
static class StressBurner
{
    static CancellationTokenSource? _cts;
    static readonly object _lock = new();
    static string _mode = "idle";
    static int _threadCount = 0;
    static long _totalIters = 0;

    // Modes:
    //   cpu_single  — 1 thread, AVX2 FMA, max single-core boost + heat
    //   cpu_multi   — all threads, AVX2 FMA, max all-core load + thermals
    //   memory      — all threads, sequential + stride, max IMC/DRAM bandwidth
    //   combined    — all threads, AVX2 FMA + memory interleaved, max package power

    public static string HandleCommand(string action)
    {
        if (action.StartsWith("start"))
        {
            string mode = "cpu_multi";
            var qi = action.IndexOf('?');
            if (qi >= 0)
                foreach (var part in action[(qi+1)..].Split('&'))
                {
                    var kv = part.Split('=');
                    if (kv.Length == 2 && kv[0] == "mode") mode = kv[1];
                }
            Start(mode);
            return $"{{\"status\":\"started\",\"mode\":\"{_mode}\",\"threads\":{_threadCount}}}";
        }
        else if (action == "stop")
        {
            Stop();
            return "{\"status\":\"stopped\"}";
        }
        else if (action == "status")
        {
            long iters = Interlocked.Read(ref _totalIters);
            return $"{{\"mode\":\"{_mode}\",\"threads\":{_threadCount},\"iters\":{iters}}}";
        }
        return "{\"error\":\"unknown command\"}";
    }

    static void Start(string mode)
    {
        lock (_lock)
        {
            Stop();
            _cts = new CancellationTokenSource();
            _mode = mode;
            Interlocked.Exchange(ref _totalIters, 0);

            int cores = Environment.ProcessorCount;
            _threadCount = mode == "cpu_single" ? 1 : cores;

            var token = _cts.Token;
            for (int i = 0; i < _threadCount; i++)
            {
                int idx = i;
                new Thread(() => BurnLoop(mode, idx, token))
                {
                    IsBackground = true,
                    Priority = ThreadPriority.Highest,
                }.Start();
            }
            Console.WriteLine($"[Stress] {mode} started — {_threadCount} threads");
        }
    }

    static void Stop()
    {
        lock (_lock)
        {
            _cts?.Cancel(); _cts?.Dispose(); _cts = null;
            _mode = "idle"; _threadCount = 0;
            Console.WriteLine("[Stress] Stopped.");
        }
    }

    // ── Sink — prevents JIT dead-code elimination of FMA results ─────────────
    // NoInlining forces the JIT to treat this as a real use of the value,
    // so it cannot eliminate the FMA chains above it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Sink(double v) { }
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void SinkF(float v) { }

    // ── AVX2 FMA burn — MAXIMUM thermal output ────────────────────────────────
    // FP32 + FP64 dual-port: forces both FP execution units simultaneously
    //   - 16 FP32 chains × 8 floats  = 128 FP32 FMAs per inner iter
    //   - 16 FP64 chains × 4 doubles = 64  FP64 FMAs per inner iter
    //   - 1000-unrolled inner loop = 192000 FP ops per outer iter
    //   - Fills ALL YMM registers (ymm0–ymm15) — no spills, max register pressure
    //   - Equivalent to Prime95 Small FFT but higher sustained power on Zen4/Raptor Lake
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void AvxFmaBurn(CancellationToken token)
    {
        if (Fma.IsSupported && Avx.IsSupported)
        {
            // ── 16 FP32 chains (ymm0–ymm15) ────────────────────────────────
            var a  = Vector256.Create(1.10f, 1.11f, 1.12f, 1.13f, 1.14f, 1.15f, 1.16f, 1.17f);
            var b  = Vector256.Create(1.20f, 1.21f, 1.22f, 1.23f, 1.24f, 1.25f, 1.26f, 1.27f);
            var c  = Vector256.Create(1.30f, 1.31f, 1.32f, 1.33f, 1.34f, 1.35f, 1.36f, 1.37f);
            var d  = Vector256.Create(1.40f, 1.41f, 1.42f, 1.43f, 1.44f, 1.45f, 1.46f, 1.47f);
            var e  = Vector256.Create(1.50f, 1.51f, 1.52f, 1.53f, 1.54f, 1.55f, 1.56f, 1.57f);
            var f  = Vector256.Create(1.60f, 1.61f, 1.62f, 1.63f, 1.64f, 1.65f, 1.66f, 1.67f);
            var g  = Vector256.Create(0.90f, 0.91f, 0.92f, 0.93f, 0.94f, 0.95f, 0.96f, 0.97f);
            var h  = Vector256.Create(0.80f, 0.81f, 0.82f, 0.83f, 0.84f, 0.85f, 0.86f, 0.87f);
            var ii = Vector256.Create(0.70f, 0.71f, 0.72f, 0.73f, 0.74f, 0.75f, 0.76f, 0.77f);
            var jj = Vector256.Create(0.60f, 0.61f, 0.62f, 0.63f, 0.64f, 0.65f, 0.66f, 0.67f);
            var k  = Vector256.Create(1.70f, 1.71f, 1.72f, 1.73f, 1.74f, 1.75f, 1.76f, 1.77f);
            var l  = Vector256.Create(1.80f, 1.81f, 1.82f, 1.83f, 1.84f, 1.85f, 1.86f, 1.87f);
            var m  = Vector256.Create(1.90f, 1.91f, 1.92f, 1.93f, 1.94f, 1.95f, 1.96f, 1.97f);
            var n  = Vector256.Create(0.50f, 0.51f, 0.52f, 0.53f, 0.54f, 0.55f, 0.56f, 0.57f);
            var o  = Vector256.Create(0.40f, 0.41f, 0.42f, 0.43f, 0.44f, 0.45f, 0.46f, 0.47f);
            var p  = Vector256.Create(0.30f, 0.31f, 0.32f, 0.33f, 0.34f, 0.35f, 0.36f, 0.37f);

            // ── 16 FP64 chains — hits the other FP execution port simultaneously ──
            var da = Vector256.Create(1.100000001, 1.110000001, 1.120000001, 1.130000001);
            var db = Vector256.Create(1.200000002, 1.210000002, 1.220000002, 1.230000002);
            var dc = Vector256.Create(0.900000003, 0.910000003, 0.920000003, 0.930000003);
            var dd = Vector256.Create(0.800000004, 0.810000004, 0.820000004, 0.830000004);
            var de = Vector256.Create(1.300000005, 1.310000005, 1.320000005, 1.330000005);
            var df = Vector256.Create(0.700000006, 0.710000006, 0.720000006, 0.730000006);
            var dg = Vector256.Create(1.400000007, 1.410000007, 1.420000007, 1.430000007);
            var dh = Vector256.Create(0.600000008, 0.610000008, 0.620000008, 0.630000008);
            var di = Vector256.Create(1.500000009, 1.510000009, 1.520000009, 1.530000009);
            var dj = Vector256.Create(0.500000010, 0.510000010, 0.520000010, 0.530000010);
            var dk = Vector256.Create(1.600000011, 1.610000011, 1.620000011, 1.630000011);
            var dl = Vector256.Create(0.400000012, 0.410000012, 0.420000012, 0.430000012);
            var dm = Vector256.Create(1.700000013, 1.710000013, 1.720000013, 1.730000013);
            var dn = Vector256.Create(0.300000014, 0.310000014, 0.320000014, 0.330000014);
            var doo= Vector256.Create(1.800000015, 1.810000015, 1.820000015, 1.830000015);
            var dp = Vector256.Create(0.200000016, 0.210000016, 0.220000016, 0.230000016);

            var mulUp    = Vector256.Create(1.00000007f);
            var mulDown  = Vector256.Create(0.99999993f);
            var addC     = Vector256.Create(0.00000001f);
            var dmulUp   = Vector256.Create(1.000000007);
            var dmulDown = Vector256.Create(0.999999993);
            var daddC    = Vector256.Create(0.000000001);

            while (!token.IsCancellationRequested)
            {
                // 1000-unrolled × 16 FP32 chains + 16 FP64 chains
                for (int nn = 0; nn < 1000; nn++)
                {
                    // FP32 chains
                    a  = Fma.MultiplyAdd(a,  mulUp,   addC);
                    b  = Fma.MultiplyAdd(b,  mulUp,   addC);
                    c  = Fma.MultiplyAdd(c,  mulUp,   addC);
                    d  = Fma.MultiplyAdd(d,  mulUp,   addC);
                    e  = Fma.MultiplyAdd(e,  mulUp,   addC);
                    f  = Fma.MultiplyAdd(f,  mulUp,   addC);
                    g  = Fma.MultiplyAdd(g,  mulDown, addC);
                    h  = Fma.MultiplyAdd(h,  mulDown, addC);
                    ii = Fma.MultiplyAdd(ii, mulDown, addC);
                    jj = Fma.MultiplyAdd(jj, mulDown, addC);
                    k  = Fma.MultiplyAdd(k,  mulUp,   addC);
                    l  = Fma.MultiplyAdd(l,  mulDown, addC);
                    m  = Fma.MultiplyAdd(m,  mulUp,   addC);
                    n  = Fma.MultiplyAdd(n,  mulDown, addC);
                    o  = Fma.MultiplyAdd(o,  mulDown, addC);
                    p  = Fma.MultiplyAdd(p,  mulDown, addC);
                    // FP64 chains (interleaved — both ports busy)
                    da  = Fma.MultiplyAdd(da,  dmulUp,   daddC);
                    db  = Fma.MultiplyAdd(db,  dmulUp,   daddC);
                    dc  = Fma.MultiplyAdd(dc,  dmulDown, daddC);
                    dd  = Fma.MultiplyAdd(dd,  dmulDown, daddC);
                    de  = Fma.MultiplyAdd(de,  dmulUp,   daddC);
                    df  = Fma.MultiplyAdd(df,  dmulDown, daddC);
                    dg  = Fma.MultiplyAdd(dg,  dmulUp,   daddC);
                    dh  = Fma.MultiplyAdd(dh,  dmulDown, daddC);
                    di  = Fma.MultiplyAdd(di,  dmulUp,   daddC);
                    dj  = Fma.MultiplyAdd(dj,  dmulDown, daddC);
                    dk  = Fma.MultiplyAdd(dk,  dmulUp,   daddC);
                    dl  = Fma.MultiplyAdd(dl,  dmulDown, daddC);
                    dm  = Fma.MultiplyAdd(dm,  dmulUp,   daddC);
                    dn  = Fma.MultiplyAdd(dn,  dmulDown, daddC);
                    doo = Fma.MultiplyAdd(doo, dmulUp,   daddC);
                    dp  = Fma.MultiplyAdd(dp,  dmulDown, daddC);
                }

                // Sink all chains — force JIT to keep every register alive
                SinkF(Avx.Add(Avx.Add(Avx.Add(a, b), Avx.Add(c, d)),
                       Avx.Add(Avx.Add(e, f), Avx.Add(g, h)))[0]);
                SinkF(Avx.Add(Avx.Add(ii, jj), Avx.Add(Avx.Add(k, l),
                       Avx.Add(Avx.Add(m, n), Avx.Add(o, p))))[0]);
                Sink(Avx.Add(Avx.Add(da, db), Avx.Add(dc, dd))[0]);
                Sink(Avx.Add(Avx.Add(de, df), Avx.Add(dg, dh))[0]);
                Sink(Avx.Add(Avx.Add(di, dj), Avx.Add(dk, dl))[0]);
                Sink(Avx.Add(Avx.Add(dm, dn), Avx.Add(doo, dp))[0]);
                Interlocked.Add(ref _totalIters, 1000 * (16 * 8 + 16 * 4));
            }
        }
        else
        {
            // Scalar fallback — 16 independent chains
            double sa=1.1,sb=1.2,sc=1.3,sd=1.4,se=1.5,sf2=1.6,sg=0.9,sh=0.8,
                   si=0.7,sj=0.6,sk=1.7,sl=1.8,sm=1.9,sn=0.5,so=0.4,sp=0.3;
            while (!token.IsCancellationRequested)
            {
                for (int nn = 0; nn < 10000; nn++)
                {
                    sa=sa*1.0000001+0.0000001; sb=sb*1.0000002+0.0000002;
                    sc=sc*0.9999999+0.0000001; sd=sd*0.9999998+0.0000002;
                    se=se*1.0000003+0.0000001; sf2=sf2*0.9999997+0.0000003;
                    sg=sg*1.0000004+0.0000001; sh=sh*0.9999996+0.0000004;
                    si=si*1.0000005+0.0000001; sj=sj*0.9999995+0.0000005;
                    sk=sk*1.0000006+0.0000001; sl=sl*0.9999994+0.0000006;
                    sm=sm*1.0000007+0.0000001; sn=sn*0.9999993+0.0000007;
                    so=so*1.0000008+0.0000001; sp=sp*0.9999992+0.0000008;
                }
                Sink(sa+sb+sc+sd+se+sf2+sg+sh+si+sj+sk+sl+sm+sn+so+sp);
                Interlocked.Add(ref _totalIters, 10000 * 16);
            }
        }
    }

    // ── Memory burn — saturates IMC + all DRAM channels ──────────────────────
    // 4 passes per iteration:
    //   1. Sequential AVX2 read+write (max bandwidth, hardware prefetcher maxed)
    //   2. Stride-127 random-ish (prime stride — busts prefetcher, cache misses)
    //   3. Reverse sequential (different access pattern, keeps IMC hot)
    //   4. Random scatter write (xorshift PRNG — unpredictable addresses, reveals errors)
    // 512MB per thread — 2× previous, forces real DRAM traffic even on large L3 (7800X3D 96MB)
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void MemoryBurn(int idx, CancellationToken token)
    {
        int size = 64 * 1024 * 1024; // 512MB per thread (doubles)
        double[] A, B;
        try   { A = new double[size]; B = new double[size]; }
        catch (OutOfMemoryException)
        {
            size = 16 * 1024 * 1024; // 128MB fallback
            try { A = new double[size]; B = new double[size]; }
            catch { size = 4 * 1024 * 1024; A = new double[size]; B = new double[size]; }
        }

        for (int nn = 0; nn < size; nn++)
        {
            A[nn] = 1.0 + idx * 0.000001 + nn * 0.0000000001;
            B[nn] = 1.0000003 + nn * 0.0000000002;
        }

        int stridePos = (idx * 127) % size;
        var vAdd = Vector256.Create(0.0000001);

        // xorshift64 state for random scatter pass (per-thread seed)
        ulong xorState = (ulong)(0xdeadbeef + idx * 0x9e3779b9 + 1);

        while (!token.IsCancellationRequested)
        {
            // Pass 1: sequential forward AVX2 — hardware prefetcher maxed
            if (Avx.IsSupported)
            {
                unsafe
                {
                    fixed (double* pA = A, pB = B)
                    {
                        for (int nn = 0; nn <= size - 4; nn += 4)
                        {
                            var va = Avx.LoadVector256(pA + nn);
                            var vb = Avx.LoadVector256(pB + nn);
                            Avx.Store(pA + nn, Avx.Add(va, vb));
                        }
                    }
                }
            }
            else
            {
                for (int nn = 0; nn < size; nn++)
                    A[nn] = A[nn] + B[nn];
            }

            // Pass 2: stride-127 — non-power-of-2, defeats prefetcher
            for (int nn = 0; nn < 4 * 1024 * 1024; nn++)
            {
                A[stridePos] = A[stridePos] * 1.0000001 + B[stridePos];
                stridePos = (stridePos + 127) % size;
            }

            // Pass 3: reverse sequential AVX2 — different direction, IMC stays hot
            if (Avx.IsSupported)
            {
                unsafe
                {
                    fixed (double* pA = A, pB = B)
                    {
                        for (int nn = size - 4; nn >= 0; nn -= 4)
                        {
                            var va = Avx.LoadVector256(pA + nn);
                            var vb = Avx.LoadVector256(pB + nn);
                            Avx.Store(pA + nn, Avx.Add(va, vAdd));
                            _ = vb[0];
                        }
                    }
                }
            }
            else
            {
                for (int nn = size - 1; nn >= 0; nn--)
                    A[nn] = A[nn] + 0.0000001;
            }

            // Pass 4: random scatter write — xorshift64 PRNG, fully unpredictable
            // This is what reveals instability: prefetcher cannot help, every access is a cache miss
            for (int nn = 0; nn < 2 * 1024 * 1024; nn++)
            {
                xorState ^= xorState << 13;
                xorState ^= xorState >> 7;
                xorState ^= xorState << 17;
                int rpos = (int)(xorState % (ulong)size);
                A[rpos] = A[rpos] * 1.0000001 + 0.000001;
            }

            Interlocked.Add(ref _totalIters, (long)size * 3 + 6 * 1024 * 1024);
        }
    }

    // ── Combined burn — FP32+FP64 FMA + heavy memory pressure ────────────────
    // Each thread: 16 FMA outer iterations (both FP32 + FP64 chains)
    // then one sequential 128MB memory pass, then repeats.
    // Keeps both FP execution ports pegged AND forces real DRAM traffic.
    // Achieves higher package power than either test alone.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void AvxFmaMemBurn(int idx, CancellationToken token)
    {
        // 128MB buffer per thread — well above L3 on all desktop CPUs
        int memSize = 16 * 1024 * 1024; // 128MB (doubles)
        double[] mem;
        try   { mem = new double[memSize]; }
        catch { memSize = 2 * 1024 * 1024; mem = new double[memSize]; }
        for (int nn = 0; nn < memSize; nn++)
            mem[nn] = 1.0 + idx * 0.000001 + nn * 0.0000000001;

        // Same 24-chain FP32 register setup as AvxFmaBurn
        if (Fma.IsSupported && Avx.IsSupported)
        {
            var a  = Vector256.Create(1.10f, 1.11f, 1.12f, 1.13f, 1.14f, 1.15f, 1.16f, 1.17f);
            var b  = Vector256.Create(1.20f, 1.21f, 1.22f, 1.23f, 1.24f, 1.25f, 1.26f, 1.27f);
            var c  = Vector256.Create(1.30f, 1.31f, 1.32f, 1.33f, 1.34f, 1.35f, 1.36f, 1.37f);
            var d  = Vector256.Create(1.40f, 1.41f, 1.42f, 1.43f, 1.44f, 1.45f, 1.46f, 1.47f);
            var e  = Vector256.Create(1.50f, 1.51f, 1.52f, 1.53f, 1.54f, 1.55f, 1.56f, 1.57f);
            var f  = Vector256.Create(1.60f, 1.61f, 1.62f, 1.63f, 1.64f, 1.65f, 1.66f, 1.67f);
            var g  = Vector256.Create(0.90f, 0.91f, 0.92f, 0.93f, 0.94f, 0.95f, 0.96f, 0.97f);
            var h  = Vector256.Create(0.80f, 0.81f, 0.82f, 0.83f, 0.84f, 0.85f, 0.86f, 0.87f);
            var ii = Vector256.Create(0.70f, 0.71f, 0.72f, 0.73f, 0.74f, 0.75f, 0.76f, 0.77f);
            var jj = Vector256.Create(0.60f, 0.61f, 0.62f, 0.63f, 0.64f, 0.65f, 0.66f, 0.67f);
            var k  = Vector256.Create(1.70f, 1.71f, 1.72f, 1.73f, 1.74f, 1.75f, 1.76f, 1.77f);
            var l  = Vector256.Create(1.80f, 1.81f, 1.82f, 1.83f, 1.84f, 1.85f, 1.86f, 1.87f);
            var mm = Vector256.Create(1.90f, 1.91f, 1.92f, 1.93f, 1.94f, 1.95f, 1.96f, 1.97f);
            var nn = Vector256.Create(0.50f, 0.51f, 0.52f, 0.53f, 0.54f, 0.55f, 0.56f, 0.57f);
            var oo = Vector256.Create(0.40f, 0.41f, 0.42f, 0.43f, 0.44f, 0.45f, 0.46f, 0.47f);
            var pp = Vector256.Create(0.30f, 0.31f, 0.32f, 0.33f, 0.34f, 0.35f, 0.36f, 0.37f);
            var q  = Vector256.Create(2.00f, 2.01f, 2.02f, 2.03f, 2.04f, 2.05f, 2.06f, 2.07f);
            var r  = Vector256.Create(2.10f, 2.11f, 2.12f, 2.13f, 2.14f, 2.15f, 2.16f, 2.17f);
            var ss = Vector256.Create(0.20f, 0.21f, 0.22f, 0.23f, 0.24f, 0.25f, 0.26f, 0.27f);
            var tt = Vector256.Create(0.10f, 0.11f, 0.12f, 0.13f, 0.14f, 0.15f, 0.16f, 0.17f);
            var u  = Vector256.Create(2.20f, 2.21f, 2.22f, 2.23f, 2.24f, 2.25f, 2.26f, 2.27f);
            var vv = Vector256.Create(2.30f, 2.31f, 2.32f, 2.33f, 2.34f, 2.35f, 2.36f, 2.37f);
            var ww = Vector256.Create(0.85f, 0.86f, 0.87f, 0.88f, 0.89f, 0.90f, 0.91f, 0.92f);
            var xx = Vector256.Create(0.75f, 0.76f, 0.77f, 0.78f, 0.79f, 0.80f, 0.81f, 0.82f);

            var mulUp   = Vector256.Create(1.00000007f);
            var mulDown = Vector256.Create(0.99999993f);
            var addC    = Vector256.Create(0.00000001f);
            var vAdd    = Vector256.Create(0.0000001);

            int outerCount = 0;
            while (!token.IsCancellationRequested)
            {
                // 16 FMA outer iterations (same engine as AvxFmaBurn but interleaved with memory)
                for (int rep = 0; rep < 16 && !token.IsCancellationRequested; rep++)
                {
                    for (int n = 0; n < 500; n++)
                    {
                        a  = Fma.MultiplyAdd(a,  mulUp,   addC);
                        b  = Fma.MultiplyAdd(b,  mulUp,   addC);
                        c  = Fma.MultiplyAdd(c,  mulUp,   addC);
                        d  = Fma.MultiplyAdd(d,  mulUp,   addC);
                        e  = Fma.MultiplyAdd(e,  mulUp,   addC);
                        f  = Fma.MultiplyAdd(f,  mulUp,   addC);
                        g  = Fma.MultiplyAdd(g,  mulDown, addC);
                        h  = Fma.MultiplyAdd(h,  mulDown, addC);
                        ii = Fma.MultiplyAdd(ii, mulDown, addC);
                        jj = Fma.MultiplyAdd(jj, mulDown, addC);
                        k  = Fma.MultiplyAdd(k,  mulUp,   addC);
                        l  = Fma.MultiplyAdd(l,  mulDown, addC);
                        mm = Fma.MultiplyAdd(mm, mulUp,   addC);
                        nn = Fma.MultiplyAdd(nn, mulDown, addC);
                        oo = Fma.MultiplyAdd(oo, mulDown, addC);
                        pp = Fma.MultiplyAdd(pp, mulDown, addC);
                        q  = Fma.MultiplyAdd(q,  mulUp,   addC);
                        r  = Fma.MultiplyAdd(r,  mulUp,   addC);
                        ss = Fma.MultiplyAdd(ss, mulDown, addC);
                        tt = Fma.MultiplyAdd(tt, mulDown, addC);
                        u  = Fma.MultiplyAdd(u,  mulUp,   addC);
                        vv = Fma.MultiplyAdd(vv, mulUp,   addC);
                        ww = Fma.MultiplyAdd(ww, mulDown, addC);
                        xx = Fma.MultiplyAdd(xx, mulDown, addC);
                    }
                    var s1 = Avx.Add(Avx.Add(Avx.Add(a, b), Avx.Add(c, d)),
                             Avx.Add(Avx.Add(Avx.Add(e, f), Avx.Add(g, h)),
                             Avx.Add(Avx.Add(ii, jj), Avx.Add(k, l))));
                    var s2 = Avx.Add(Avx.Add(Avx.Add(mm, nn), Avx.Add(oo, pp)),
                             Avx.Add(Avx.Add(Avx.Add(q, r), Avx.Add(ss, tt)),
                             Avx.Add(Avx.Add(u, vv), Avx.Add(ww, xx))));
                    SinkF(Avx.Add(s1, s2)[0]);
                    Interlocked.Add(ref _totalIters, 500 * 24);
                }

                // One sequential memory pass — forces real DRAM traffic
                unsafe
                {
                    fixed (double* pM = mem)
                    {
                        for (int n = 0; n <= memSize - 4; n += 4)
                        {
                            var vm = Avx.LoadVector256(pM + n);
                            Avx.Store(pM + n, Avx.Add(vm, vAdd));
                        }
                    }
                }
                Interlocked.Add(ref _totalIters, memSize);
                outerCount++;
            }
        }
        else
        {
            // Scalar fallback
            double sa=1.1,sb=1.2,sc=1.3,sd=1.4;
            int mp = 0;
            while (!token.IsCancellationRequested)
            {
                for (int n = 0; n < 10000; n++)
                {
                    sa=sa*1.0000001+0.0000001; sb=sb*1.0000002+0.0000002;
                    sc=sc*0.9999999+0.0000001; sd=sd*0.9999998+0.0000002;
                }
                Sink(sa+sb+sc+sd);
                mem[mp] = mem[mp] * 1.0000001 + 0.0000001;
                mp = (mp + 127) % memSize;
                Interlocked.Add(ref _totalIters, 10000 * 4);
            }
        }
    }

    static void BurnLoop(string mode, int idx, CancellationToken token)
    {
        switch (mode)
        {
            // ── Test 1a: CPU Single Core ──────────────────────────────────────
            // 1 thread, AVX2 FMA, keeps boost clock maxed, max single-core heat
            case "cpu_single":
                AvxFmaBurn(token);
                break;

            // ── Test 1b: CPU Multi Core ───────────────────────────────────────
            // All threads, AVX2 FMA, max all-core load, max package thermals
            // Equivalent to Prime95 Small FFT — highest possible CPU temp
            case "cpu_multi":
                AvxFmaBurn(token);
                break;

            // ── Test 2: Memory / IMC ──────────────────────────────────────────
            // All threads, 256MB per thread sequential + stride
            // Saturates DDR5-6000 dual channel, stresses IMC hard
            // On 7800X3D: will stress the memory controller directly on the CCD
            case "memory":
                MemoryBurn(idx, token);
                break;

            // ── Test 3: Combined — absolute max package power ─────────────────
            case "combined":
                AvxFmaMemBurn(idx, token);
                break;

            // ── Test 4: Linpack DGEMM ─────────────────────────────────────────
            // Tiled 2048×2048 FP64 matrix multiply (DGEMM) — same workload as
            // Intel Linpack / HPL benchmark. Real data dependencies mean the CPU
            // cannot speculate or eliminate work, forcing true max FP throughput.
            // AVX2 inner kernel: 4 doubles × 8 FMA chains = 32 FP64 FMAs/iter.
            // Hotter than pure FMA burn because every iteration reads 3 matrices
            // → cache pressure + FP execution ports pegged simultaneously.
            case "linpack":
                LinpackDgemm(idx, token);
                break;

            default:
                goto case "cpu_multi";
        }
    }

    // ── Linpack-style DGEMM — EXTREME ────────────────────────────────────────
    // N=3072: 3×3072³ ≈ 58 billion FMAs per pass (vs 17B at N=2048)
    // TILE=96: fills ~18KB of L1 per tile triplet, keeps registers hot
    // 3 matrices × 3072² × 8B = ~226MB per thread — well above any L3
    // Reveals CPU instability that smaller workloads miss
    [MethodImpl(MethodImplOptions.NoInlining)]
    static unsafe void LinpackDgemm(int idx, CancellationToken token)
    {
        const int N    = 3072;  // 3× more FMAs than N=2048
        const int TILE = 96;    // L1-friendly tile (3×96×96×8 = ~221KB, fits in L2)

        double[]? A_arr, B_arr, C_arr;
        try
        {
            A_arr = new double[N * N];
            B_arr = new double[N * N];
            C_arr = new double[N * N];
        }
        catch (OutOfMemoryException)
        {
            goto scalar_fallback;
        }

        // Fill with non-trivial values so JIT can't optimize away
        for (int i = 0; i < N * N; i++)
        {
            A_arr[i] = 1.0 + (i * 0.000001) + (idx * 0.0001);
            B_arr[i] = 0.5 + ((N * N - i) * 0.0000005);
        }

        // ── Tiled DGEMM loop ──────────────────────────────────────────────────
        // Tile over i,k,j — this order keeps B-tile hot in L2 across i-loop
        // Inner AVX2 kernel: accumulates 4 doubles per instruction
        fixed (double* A = A_arr, B = B_arr, C = C_arr)
        {
            while (!token.IsCancellationRequested)
            {
                // Reset C (simulates fresh DGEMM call, avoids inf accumulation)
                new Span<double>(C, N * N).Fill(0.0);

                for (int ii = 0; ii < N && !token.IsCancellationRequested; ii += TILE)
                {
                    for (int kk = 0; kk < N; kk += TILE)
                    {
                        int iMax = Math.Min(ii + TILE, N);
                        int kMax = Math.Min(kk + TILE, N);

                        for (int jj = 0; jj < N; jj += TILE)
                        {
                            int jMax = Math.Min(jj + TILE, N);

                            // ── Inner kernel: C[i,j] += A[i,k] * B[k,j] ─────────
                            for (int i = ii; i < iMax; i++)
                            {
                                double* Ci = C + i * N;
                                double* Ai = A + i * N;

                                for (int k = kk; k < kMax; k++)
                                {
                                    double aik = Ai[k];
                                    double* Bk = B + k * N;

                                    if (Avx2.IsSupported)
                                    {
                                        // AVX2: process 4 doubles per instruction
                                        var vaik = Vector256.Create(aik);
                                        int j = jj;
                                        for (; j <= jMax - 4; j += 4)
                                        {
                                            var vc  = Avx.LoadVector256(Ci + j);
                                            var vb  = Avx.LoadVector256(Bk + j);
                                            var res = Fma.IsSupported
                                                ? Fma.MultiplyAdd(vaik, vb, vc)
                                                : Avx.Add(vc, Avx.Multiply(vaik, vb));
                                            Avx.Store(Ci + j, res);
                                        }
                                        // Scalar tail
                                        for (; j < jMax; j++)
                                            Ci[j] += aik * Bk[j];
                                    }
                                    else
                                    {
                                        for (int j = jj; j < jMax; j++)
                                            Ci[j] += aik * Bk[j];
                                    }
                                }
                            }
                        }
                    }

                    // Count FMAs per tile-row: 2 × TILE × N × N
                    // (N/TILE tile-rows per pass, so total still = 2 × N³)
                    Interlocked.Add(ref _totalIters, 2L * TILE * N * N);
                }

                // Sink one result element to prevent dead-code elimination
                Sink(C[N / 2 * N + N / 2]);
            }
        }
        return;

        scalar_fallback:
        // Tiny 256×256 scalar fallback if OOM
        const int Ns = 256;
        double[] sa = new double[Ns * Ns];
        double[] sb = new double[Ns * Ns];
        double[] sc = new double[Ns * Ns];
        for (int i = 0; i < Ns * Ns; i++) { sa[i] = 1.0 + i * 0.001; sb[i] = 0.5 + i * 0.0005; }
        while (!token.IsCancellationRequested)
        {
            for (int i = 0; i < Ns; i++)
            for (int k = 0; k < Ns; k++)
            for (int j = 0; j < Ns; j++)
                sc[i * Ns + j] += sa[i * Ns + k] * sb[k * Ns + j];
            Interlocked.Add(ref _totalIters, 2L * Ns * Ns * Ns);
            Sink(sc[Ns / 2 * Ns + Ns / 2]);
        }
    }
}

// ── RAM Tester — TM5-style pattern tests ─────────────────────────────────────
// Runs inside Windows user space — tests allocated virtual memory.
// Finds errors caused by unstable XMP/EXPO timings, IMC instability, etc.
// 15 tests total, each with a different pattern, reported per-test.
static class RamTester
{
    static Thread?   _thread;
    static volatile bool _running  = false;
    static volatile bool _stopReq  = false;
    static readonly object _lock   = new();

    // Live state (read by /ram/status)
    static int    _currentTest  = 0;
    static int    _totalTests   = 15;
    static long   _totalErrors  = 0;
    static string _currentName  = "";
    static string _phase        = "idle"; // idle | running | done | stopped
    static long   _targetMb     = 0;      // 0 = auto (70% available)
    static readonly List<string> _log = new();

    // ── Pattern definitions (TM5-inspired) ───────────────────────────────────
    static readonly (string Name, Func<int, ulong> Pattern)[] _tests = new[]
    {
        ("Solid 0x00000000",    (Func<int,ulong>)(_ => 0x0000000000000000UL)),
        ("Solid 0xFFFFFFFF",    _ => 0xFFFFFFFFFFFFFFFFUL),
        ("Checkerboard A",      _ => 0xAAAAAAAAAAAAAAAAUL),
        ("Checkerboard B",      _ => 0x5555555555555555UL),
        ("Walking Ones",        i => 1UL << (i % 64)),
        ("Walking Zeros",       i => ~(1UL << (i % 64))),
        ("March C- Up",         i => (ulong)(i & 1) == 0 ? 0UL : 0xFFFFFFFFFFFFFFFFUL),
        ("March C- Down",       i => (ulong)(i & 1) == 0 ? 0xFFFFFFFFFFFFFFFFUL : 0UL),
        ("Mats+ Pattern",       i => (ulong)i * 0x0101010101010101UL),
        ("Alternating 0x0F",    _ => 0x0F0F0F0F0F0F0F0FUL),
        ("Alternating 0xF0",    _ => 0xF0F0F0F0F0F0F0F0UL),
        ("Addr XOR Pattern",    i => (ulong)i ^ 0xDEADBEEFDEADBEEFUL),
        ("Double Checkerboard", i => (ulong)(i % 2) * 0xFFFFFFFFFFFFFFFFUL),
        ("Byte Rotate",         i => (ulong)(0xABUL << ((i % 8) * 8))),
        ("Random Seed",         i => (ulong)i * 6364136223846793005UL + 1442695040888963407UL),
    };

    public static string HandleCommand(string action)
    {
        // Parse action + optional query string: "start?mb=1024"
        string cmd = action;
        long   mb  = 0;
        var qi = action.IndexOf('?');
        if (qi >= 0)
        {
            cmd = action[..qi];
            foreach (var part in action[(qi + 1)..].Split('&'))
            {
                var kv = part.Split('=');
                if (kv.Length == 2 && kv[0] == "mb" && long.TryParse(kv[1], out long v))
                    mb = v;
            }
        }

        if (cmd == "start")
        {
            lock (_lock)
            {
                if (_running) return "{\"status\":\"already_running\"}";
                _stopReq     = false;
                _running     = true;
                _totalErrors = 0;
                _currentTest = 0;
                _phase       = "running";
                _targetMb    = mb;   // 0 = auto
                _log.Clear();
                _thread = new Thread(RunTests) { IsBackground = true };
                _thread.Start();
            }
            return "{\"status\":\"started\"}";
        }
        else if (cmd == "stop")
        {
            _stopReq = true;
            return "{\"status\":\"stopping\"}";
        }
        else if (cmd == "status")
        {
            string logSnapshot;
            lock (_log) { logSnapshot = JsonSerializer.Serialize(_log); }
            return $"{{\"phase\":\"{_phase}\"," +
                   $"\"current_test\":{_currentTest}," +
                   $"\"total_tests\":{_totalTests}," +
                   $"\"current_name\":\"{_currentName}\"," +
                   $"\"total_errors\":{_totalErrors}," +
                   $"\"log\":{logSnapshot}}}";
        }
        return "{\"error\":\"unknown command\"}";
    }

    static void AddLog(string msg)
    {
        lock (_log)
        {
            _log.Add(msg);
            if (_log.Count > 500) _log.RemoveAt(0);
        }
        Console.WriteLine($"[RAM] {msg}");
    }

    static void RunTests()
    {
        long allocBytes;
        if (_targetMb > 0)
        {
            // User-specified size — cap at 90% of available to avoid OOM
            long available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            long maxSafe   = (long)(available * 0.90);
            allocBytes     = Math.Min(_targetMb * 1024L * 1024L, maxSafe);
            AddLog($"User selected {_targetMb} MB " +
                   (allocBytes < _targetMb * 1024L * 1024L ? "(capped to 90% available)" : ""));
        }
        else
        {
            // Auto: 70% of available RAM
            long available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            allocBytes     = (long)(available * 0.70);
            AddLog($"Auto size: {allocBytes / 1024 / 1024} MB (70% of available)");
        }

        int count = (int)Math.Min(allocBytes / 8, int.MaxValue - 16L);
        AddLog($"Allocating {(long)count * 8 / 1024 / 1024} MB...");

        ulong[]? buf;
        try { buf = new ulong[count]; }
        catch (OutOfMemoryException)
        {
            count = count / 2;
            try { buf = new ulong[count]; }
            catch { AddLog("ERROR: Could not allocate memory."); _phase = "done"; _running = false; return; }
            AddLog($"OOM — fell back to {(long)count * 8 / 1024 / 1024} MB");
        }

        AddLog($"Allocated {(long)count * 8 / 1024 / 1024} MB ({count:N0} ulong cells).");
        AddLog($"Running {_totalTests} tests...");
        AddLog("─────────────────────────────────────");

        long totalErrors = 0;

        for (int t = 0; t < _tests.Length; t++)
        {
            if (_stopReq) break;

            _currentTest = t + 1;
            _currentName = _tests[t].Name;
            var patternFn = _tests[t].Pattern;

            AddLog($"Test {t+1}/{_totalTests}: {_currentName}");

            // ── Write pass ────────────────────────────────────────────────────
            for (int i = 0; i < count; i++)
            {
                if (_stopReq) break;
                buf[i] = patternFn(i);
            }
            if (_stopReq) break;

            // ── Read+verify pass ──────────────────────────────────────────────
            long errors = 0;
            for (int i = 0; i < count; i++)
            {
                ulong expected = patternFn(i);
                ulong actual   = buf[i];
                if (actual != expected)
                {
                    errors++;
                    if (errors <= 3)
                        AddLog($"  ERROR at cell {i}: expected 0x{expected:X16}, got 0x{actual:X16}");
                }
            }

            totalErrors  += errors;
            _totalErrors  = totalErrors;

            if (errors == 0)
                AddLog($"  ✓ PASS — no errors");
            else
                AddLog($"  ✗ FAIL — {errors:N0} errors found in test {t+1}");

            AddLog("─────────────────────────────────────");
        }

        buf = null;
        GC.Collect();

        if (_stopReq)
        {
            AddLog("Test stopped by user.");
            _phase = "stopped";
        }
        else
        {
            AddLog($"All tests complete. Total errors: {totalErrors}");
            if (totalErrors == 0)
                AddLog("✓ RAM appears stable with current settings.");
            else
                AddLog($"✗ {totalErrors} errors detected — check XMP/EXPO timings or voltages.");
            _phase = "done";
        }

        _running = false;
    }
}

// SMN (System Management Network) access for AMD Zen CPUs via PawnIO.
// LibreHardwareMonitor 0.9.5+ dropped WinRing0 (blocked by Windows' vulnerable
// driver blocklist) and ships signed PawnIO modules instead; AmdFamily17
// exposes ReadSmn for family 17h and newer (Zen1–Zen5).
static class AmdSmn
{
    static readonly object _lock = new();
    static LibreHardwareMonitor.PawnIo.AmdFamily17? _mod;
    static bool _tried;
    public static string Status { get; private set; } = "not initialized";

    public static bool Available
    {
        get { lock (_lock) { EnsureOpen(); return _mod != null; } }
    }

    static void EnsureOpen()
    {
        if (_tried) return;
        _tried = true;
        try
        {
            if (!LibreHardwareMonitor.PawnIo.PawnIo.IsInstalled)
            {
                Status = "PawnIO driver not installed";
                return;
            }
            // Family 17h+ only — the module refuses to load on other CPUs
            _mod = new LibreHardwareMonitor.PawnIo.AmdFamily17();
            Status = "ok";
        }
        catch (Exception ex)
        {
            _mod = null;
            Status = $"AMD SMN module unavailable: {ex.Message}";
        }
    }

    public static bool TryRead(uint addr, out uint value)
    {
        value = 0;
        lock (_lock)
        {
            EnsureOpen();
            if (_mod == null) return false;
            try { value = _mod.ReadSmn(addr); return true; }
            catch (Exception ex) { Status = $"SMN read failed: {ex.Message}"; return false; }
        }
    }
}
