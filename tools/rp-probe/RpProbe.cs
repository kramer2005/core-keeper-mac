// Runtime probe for the render pipeline: reads back the global lighting textures a few times per session and logs
// statistics, so a black light texture can be told apart from a shader or binding problem.
// Enabled with MACPORT_PROBE=1; MACPORT_PROBE_TEXTURES overrides the comma separated global texture names.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Text;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace MacPort
{
    public static class RpProbe
    {
        private static int s_frame, s_rounds;
        private static bool? s_enabled;
        private static string[] s_names = { "_VolumetricLight", "_VolumetricLightDirect", "_IndirectIrradiance" };

        private static bool s_logged;
        // Called with the value of the 'volumetric light blur enabled' flag in VolumetricLightRenderFeature.ExecuteLate.
        // On Metal the blur branch (CopyTexture 3D slice -> 2D, blur, copy back) wipes the direct light and leaves items and
        // water black, so it is OFF by default. MACPORT_KEEP_BLUR=1 restores the original behaviour (A/B tests).
        public static bool BlurFlag(bool original)
        {
            bool force = Environment.GetEnvironmentVariable("MACPORT_KEEP_BLUR") == null;
            if (!s_logged && Environment.GetEnvironmentVariable("MACPORT_PROBE") != null)
            {
                s_logged = true;
                Debug.Log("MacPort probe: volumetric light blur flag original=" + original + (force ? " forced=false (default on Metal; MACPORT_KEEP_BLUR=1 to keep)" : ""));
            }
            return force ? false : original;
        }

        // ---- Safety net: a GPU hang starves WindowServer and the kernel watchdog reboots the Mac after ~120 s.
        // If no frame is started for MACPORT_WATCHDOG_SECS (default 30), log it and _exit the process first.
        [DllImport("libc", EntryPoint = "_exit")] private static extern void _exit(int code);
        private static long s_lastTick;
        private static bool s_watchdog;
        private static void StartWatchdog()
        {
            s_watchdog = true;
            if (Environment.GetEnvironmentVariable("MACPORT_NO_WATCHDOG") != null) return;
            double limit = 30;
            double.TryParse(Environment.GetEnvironmentVariable("MACPORT_WATCHDOG_SECS"), out limit);
            if (limit <= 0) limit = 30;
            var t = new Thread(() =>
            {
                while (true)
                {
                    Thread.Sleep(1000);
                    if (s_frame < 120) continue; // not during startup / scene loading
                    double idle = (DateTime.UtcNow.Ticks - Interlocked.Read(ref s_lastTick)) / 1e7;
                    if (idle > limit)
                    {
                        string msg = "MacPort WATCHDOG: no frame for " + idle.ToString("F0") + " s (frame " + s_frame + ", last compute " + s_lastCompute + "). Exiting before the system watchdog reboots the Mac.";
                        try { Debug.Log(msg); Console.Error.WriteLine(msg); } catch { }
                        Thread.Sleep(300);
                        _exit(86);
                    }
                }
            }) { IsBackground = true, Name = "MacPortWatchdog" };
            t.Start();
        }

        // ---- Compute dispatch hooks (call sites are retargeted here by managed-patch). MACPORT_COMPUTE_SKIP=all or a comma
        // separated list of shader-name substrings skips those dispatches. The first dispatch of every shader+kernel is logged
        // when MACPORT_COMPUTE_LOG is set.
        private static string[] s_skip;
        private static bool s_skipAll, s_logCompute;
        private static readonly HashSet<string> s_seen = new HashSet<string>();
        private static string s_lastCompute = "-";
        private static bool SkipCompute(ComputeShader cs, int kernel, string how, int x, int y, int z)
        {
            if (s_skip == null)
            {
                string v = Environment.GetEnvironmentVariable("MACPORT_COMPUTE_SKIP") ?? "";
                s_skipAll = v == "all";
                s_skip = v.Length == 0 || s_skipAll ? new string[0] : v.Split(',');
                s_logCompute = Environment.GetEnvironmentVariable("MACPORT_COMPUTE_LOG") != null;
            }
            string name = cs == null ? "null" : cs.name;
            s_lastCompute = name + "#" + kernel;
            bool skip = s_skipAll;
            if (!skip) foreach (string f in s_skip) if (f.Length > 0 && name.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0) { skip = true; break; }
            if (s_logCompute && s_seen.Add(name + "#" + kernel + (skip ? "S" : "")))
                Debug.Log("MacPort compute: " + how + " " + name + " kernel=" + kernel + " groups=" + x + "x" + y + "x" + z + (skip ? " SKIPPED" : ""));
            return skip;
        }
        public static void DispatchCompute(CommandBuffer cb, ComputeShader cs, int kernel, int x, int y, int z)
        { if (!SkipCompute(cs, kernel, "cb.Dispatch", x, y, z)) cb.DispatchCompute(cs, kernel, x, y, z); }
        public static void DispatchComputeIndirect(CommandBuffer cb, ComputeShader cs, int kernel, ComputeBuffer b, uint off)
        { if (!SkipCompute(cs, kernel, "cb.DispatchIndirect", 0, 0, 0)) cb.DispatchCompute(cs, kernel, b, off); }
        public static void DispatchComputeIndirectG(CommandBuffer cb, ComputeShader cs, int kernel, GraphicsBuffer b, uint off)
        { if (!SkipCompute(cs, kernel, "cb.DispatchIndirect", 0, 0, 0)) cb.DispatchCompute(cs, kernel, b, off); }
        public static void Dispatch(ComputeShader cs, int kernel, int x, int y, int z)
        { if (!SkipCompute(cs, kernel, "cs.Dispatch", x, y, z)) cs.Dispatch(kernel, x, y, z); }
        public static void DispatchIndirect(ComputeShader cs, int kernel, ComputeBuffer b, uint off)
        { if (!SkipCompute(cs, kernel, "cs.DispatchIndirect", 0, 0, 0)) cs.DispatchIndirect(kernel, b, off); }

        public static void Tick()
        {
            Interlocked.Exchange(ref s_lastTick, DateTime.UtcNow.Ticks);
            s_frame++;
            if (!s_watchdog) StartWatchdog();
            if (s_frame == 600 && Environment.GetEnvironmentVariable("MACPORT_TEST_STALL") != null) { Debug.Log("MacPort: MACPORT_TEST_STALL sleeping main thread"); Thread.Sleep(60000); }
            if (s_enabled == null)
            {
                s_enabled = Environment.GetEnvironmentVariable("MACPORT_PROBE") != null;
                string custom = Environment.GetEnvironmentVariable("MACPORT_PROBE_TEXTURES");
                if (!string.IsNullOrEmpty(custom)) s_names = custom.Split(',');
            }
            FlickerProbe();
            Stats();
            if (!s_enabled.Value) return;
            if (s_frame % 1200 != 0 || s_rounds >= 12) return;
            s_rounds++;
            foreach (string name in s_names) Probe(name.Trim());
            ProbeRenderTextures();
        }

        // ---- Frame statistics (MACPORT_STATS=1, e.g. MACPORT_STATS=1 ./build.sh run -safemode): every 300 frames log average,
        // percentile and worst frame time and memory. MACPORT_CSV=<path> also writes one row per frame, and F9 marks a
        // benchmark window (MACPORT_BENCH_SECS, default 60) whose percentiles are logged when it ends.
        private static readonly float[] s_block = new float[300];
        private static int s_statN, s_statSlow; private static double s_statSum, s_statMax; private static int s_lastStatFrame = -1;
        private static bool s_statInit, s_keyOk = true;
        private static double s_lastNow;
        private static System.IO.StreamWriter s_csv;
        private static int s_bench; private static double s_benchEnd = -1, s_benchSecs = 60;
        private static readonly List<float> s_benchMs = new List<float>();
        private static readonly FrameTiming[] s_timing = new FrameTiming[1];

        // Frame cap of the game's built-in benchmark (call site patched into Manager.Update).
        public static int BenchFps()
        {
            int fps;
            return int.TryParse(Environment.GetEnvironmentVariable("MACPORT_BENCH_FPS"), out fps) ? fps : 30;
        }

        // The built-in benchmark (-benchmark) announces its phases in the log; the measured phase becomes a bench window.
        private static void OnLog(string message, string stack, LogType type)
        {
            if (message == null || !message.StartsWith("[CK-BENCHMARK] event=benchmark_", StringComparison.Ordinal)) return;
            if (message.StartsWith("[CK-BENCHMARK] event=benchmark_start", StringComparison.Ordinal))
            {
                s_bench++; s_benchEnd = double.MaxValue; s_benchMs.Clear();
                Debug.Log("MacPort bench " + s_bench + " start (built-in benchmark): " + DisplayState());
            }
            else if (message.StartsWith("[CK-BENCHMARK] event=benchmark_end", StringComparison.Ordinal) && s_benchEnd >= 0) EndBench();
        }

        private static void Stats()
        {
            if (Environment.GetEnvironmentVariable("MACPORT_STATS") == null) return;
            int f = Time.frameCount;
            if (f == s_lastStatFrame) return;      // several cameras render per frame
            s_lastStatFrame = f;
            if (!s_statInit) InitStats();
            // Wall clock, not Time.unscaledDeltaTime: the built-in benchmark runs with a fixed capture time step.
            double now = Time.realtimeSinceStartupAsDouble;
            double ms = s_lastNow > 0 ? (now - s_lastNow) * 1000.0 : 0;
            s_lastNow = now;
            if (s_csv != null) WriteRow(f, now, ms);
            Bench(now, ms);
            s_block[s_statN] = (float)ms;
            s_statN++; s_statSum += ms; if (ms > s_statMax) s_statMax = ms; if (ms > 50) s_statSlow++;
            if (s_statN < s_block.Length) return;
            Array.Sort(s_block);
            Debug.Log("MacPort stats f=" + f + " avgMs=" + (s_statSum / s_statN).ToString("F1") + " maxMs=" + s_statMax.ToString("F0") + " slow(>50ms)=" + s_statSlow
                + " p50=" + Percentile(s_block, 50).ToString("F1") + " p95=" + Percentile(s_block, 95).ToString("F1") + " p99=" + Percentile(s_block, 99).ToString("F1")
                + " managedMB=" + (GC.GetTotalMemory(false) >> 20) + " unityMB=" + (UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() >> 20)
                + " gfxMB=" + (UnityEngine.Profiling.Profiler.GetAllocatedMemoryForGraphicsDriver() >> 20) + " rts=" + Resources.FindObjectsOfTypeAll<RenderTexture>().Length);
            s_statN = 0; s_statSum = 0; s_statMax = 0; s_statSlow = 0;
            if (s_csv != null) s_csv.Flush();
        }

        private static void InitStats()
        {
            s_statInit = true;
            Application.logMessageReceived += OnLog;
            // the built-in benchmark logs about twenty lines per frame; stack traces would dominate the frame time
            if (Environment.GetCommandLineArgs() is string[] argv && Array.IndexOf(argv, "-benchmark") >= 0)
                Application.SetStackTraceLogType(LogType.Log, StackTraceLogType.None);
            double secs;
            if (double.TryParse(Environment.GetEnvironmentVariable("MACPORT_BENCH_SECS"), out secs) && secs > 0) s_benchSecs = secs;
            string path = Environment.GetEnvironmentVariable("MACPORT_CSV");
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                s_csv = new System.IO.StreamWriter(path, false);
                s_csv.WriteLine("frame,time_s,ms,cpu_ms,gpu_ms,bench");
            }
            catch (Exception e) { Debug.Log("MacPort: cannot write " + path + ": " + e.Message); }
        }

        // cpu_ms and gpu_ms stay 0 unless the player was built with frame timing statistics.
        private static void WriteRow(int frame, double now, double ms)
        {
            FrameTimingManager.CaptureFrameTimings();
            bool have = FrameTimingManager.GetLatestTimings(1, s_timing) > 0;
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            s_csv.WriteLine(frame + "," + now.ToString("F4", ci) + "," + ms.ToString("F3", ci) + ","
                + (have ? s_timing[0].cpuFrameTime : 0).ToString("F3", ci) + "," + (have ? s_timing[0].gpuFrameTime : 0).ToString("F3", ci) + ","
                + (s_benchEnd >= 0 ? s_bench : 0));
        }

        private static void Bench(double now, double ms)
        {
            if (s_benchEnd >= 0)
            {
                s_benchMs.Add((float)ms);
                if (now >= s_benchEnd) EndBench();
                return;
            }
            if (!s_keyOk) return;
            try { if (!BenchKey()) return; }
            catch (Exception e) { s_keyOk = false; Debug.Log("MacPort: F9 benchmark key unavailable: " + e.GetType().Name); return; }
            s_bench++; s_benchEnd = now + s_benchSecs; s_benchMs.Clear();
            Debug.Log("MacPort bench " + s_bench + " start (" + s_benchSecs.ToString("F0") + " s): " + DisplayState());
        }

        private static void EndBench()
        {
            s_benchEnd = -1;
            if (s_benchMs.Count == 0) return;
            var a = s_benchMs.ToArray(); Array.Sort(a);
            double sum = 0; int over17 = 0; foreach (float v in a) { sum += v; if (v > 16.7f) over17++; }
            Debug.Log("MacPort bench " + s_bench + " end: frames=" + a.Length + " fps=" + (1000.0 * a.Length / sum).ToString("F1")
                + " p50=" + Percentile(a, 50).ToString("F1") + " p95=" + Percentile(a, 95).ToString("F1") + " p99=" + Percentile(a, 99).ToString("F1")
                + " max=" + a[a.Length - 1].ToString("F0") + " over16.7ms=" + (100.0 * over17 / a.Length).ToString("F1") + "% " + DisplayState());
            if (s_csv != null) s_csv.Flush();
        }

        private static bool BenchKey() { return Input.GetKeyDown(KeyCode.F9); }

        private static string DisplayState()
        {
            return "screen=" + Screen.width + "x" + Screen.height + " " + Screen.fullScreenMode + " display=" + Display.main.systemWidth + "x" + Display.main.systemHeight
                + " vsync=" + QualitySettings.vSyncCount + " targetFrameRate=" + Application.targetFrameRate + " maxQueuedFrames=" + QualitySettings.maxQueuedFrames
                + " threading=" + SystemInfo.renderingThreadingMode;
        }

        // Nearest-rank percentile of an ascending array.
        private static float Percentile(float[] sorted, int p)
        {
            return sorted[Math.Max(0, (p * sorted.Length + 99) / 100 - 1)];
        }

        // ---- MACPORT_FLICKER=1: from Unity frame 900 on, for 120 frames read back every 480x270 colour render target once per frame and
        // log its mean brightness ("MacPort flicker f=<frame> <name>#<id> mean=<x>"). A target that alternates between a normal value
        // and 0 on consecutive frames is the stage behind a 'one good frame, one black frame' flicker.
        private static int s_lastFlickerFrame = -1;
        private static void FlickerProbe()
        {
            if (Environment.GetEnvironmentVariable("MACPORT_FLICKER") == null) return;
            int f = Time.frameCount;
            if (f < 900 || f >= 1020 || f == s_lastFlickerFrame) return;
            s_lastFlickerFrame = f;
            foreach (var rt in Resources.FindObjectsOfTypeAll<RenderTexture>())
            {
                if (!rt.IsCreated() || rt.dimension != TextureDimension.Tex2D || rt.width != 480 || rt.height != 270) continue;
                var fmt = rt.graphicsFormat;
                if (BytesPerPixel(fmt) == 0) continue;
                string name = rt.name + "#" + rt.GetInstanceID() + "(" + fmt + ")"; int frame = f, w = rt.width, h = rt.height;
                AsyncGPUReadback.Request(rt, 0, req =>
                {
                    if (req.hasError) { Debug.Log("MacPort flicker f=" + frame + " " + name + " ERROR"); return; }
                    var data = req.GetData<byte>(0);
                    int bpp = BytesPerPixel(fmt);
                    long pixels = data.Length / bpp, step = Math.Max(1, pixels / 20000), cnt = 0; double sum = 0;
                    float[] px = new float[4];
                    for (long i = 0; i < pixels; i += step) { Decode(data, i * bpp, fmt, px); sum += px[0] + px[1] + px[2]; cnt++; }
                    Debug.Log("MacPort flicker f=" + frame + " " + name + " mean=" + (sum / 3.0 / Math.Max(1, cnt)).ToString("F4"));
                });
            }
        }

        // Render textures matched by name substring (MACPORT_PROBE_RT, default: the indirect light buffers). Round 1 also lists every
        // render texture (name, size, format) so the right names can be chosen.
        private static void ProbeRenderTextures()
        {
            string custom = Environment.GetEnvironmentVariable("MACPORT_PROBE_RT");
            string[] subs = (string.IsNullOrEmpty(custom) ? "Irradiance,Radiance,Albedo,Emission,LightTracing,SSAO,InputPass" : custom).Split(',');
            var all = Resources.FindObjectsOfTypeAll<RenderTexture>();
            if (s_rounds == 1)
            {
                var sb = new StringBuilder("MacPort probe RT list:");
                foreach (var rt in all) sb.Append("\n  '" + rt.name + "' " + rt.width + "x" + rt.height + " " + rt.dimension + " " + rt.graphicsFormat);
                Debug.Log(sb.ToString());
            }
            int n = 0;
            foreach (var rt in all)
            {
                if (!rt.IsCreated() || rt.dimension != TextureDimension.Tex2D) continue;
                bool hit = false;
                foreach (string sub in subs) if (rt.name.IndexOf(sub.Trim(), StringComparison.OrdinalIgnoreCase) >= 0) hit = true;
                if (!hit || n++ >= 16) continue;
                int round = s_rounds; string name = "RT '" + rt.name + "' " + rt.width + "x" + rt.height; GraphicsFormat fmt = rt.graphicsFormat; int w = rt.width, h = rt.height;
                AsyncGPUReadback.Request(rt, 0, req => OnReadback(round, name, fmt, w, h, 1, req));
            }
        }

        private static void Probe(string name)
        {
            Texture tex = Shader.GetGlobalTexture(name);
            if (tex == null) { Debug.Log("MacPort probe round " + s_rounds + " " + name + ": NOT BOUND"); return; }
            var rt = tex as RenderTexture;
            string info = name + ": " + tex.GetType().Name + " " + tex.width + "x" + tex.height + " dim=" + tex.dimension + " format=" + tex.graphicsFormat
                + (rt != null ? " depth=" + rt.volumeDepth + " created=" + rt.IsCreated() + " randomWrite=" + rt.enableRandomWrite : "");
            if (s_rounds <= 2) Debug.Log("MacPort probe round " + s_rounds + " " + info);
            int round = s_rounds;
            GraphicsFormat fmt = tex.graphicsFormat;
            int w = tex.width, h = tex.height, d = rt != null && tex.dimension == TextureDimension.Tex3D ? rt.volumeDepth : 1;
            AsyncGPUReadback.Request(tex, 0, req => OnReadback(round, name, fmt, w, h, d, req));
        }

        private static void OnReadback(int round, string name, GraphicsFormat fmt, int w, int h, int d, AsyncGPUReadbackRequest req)
        {
            if (req.hasError) { Debug.Log("MacPort probe round " + round + " " + name + ": readback ERROR"); return; }
            int bpp = BytesPerPixel(fmt);
            var sb = new StringBuilder("MacPort probe round " + round + " " + name + ": layers=" + req.layerCount + " bpp=" + bpp);
            if (bpp == 0) { Debug.Log(sb.Append(" (format not decoded)").ToString()); return; }
            double sumAll = 0, maxAll = 0; long nonzeroAll = 0, pixelsAll = 0;
            var perLayer = new StringBuilder();
            float[] px = new float[4];
            int layers = Math.Max(1, req.layerCount);
            for (int layer = 0; layer < layers; layer++)
            {
                NativeArray<byte> data = req.GetData<byte>(layer);
                long pixels = data.Length / bpp;
                double sum = 0; long nonzero = 0;
                long step = Math.Max(1, pixels / 40000), counted = 0;
                for (long i = 0; i < pixels; i += step)
                {
                    counted++;
                    Decode(data, i * bpp, fmt, px);
                    double v = px[0] + px[1] + px[2];
                    if (v > 0) nonzero++;
                    sum += v;
                    if (px[0] > maxAll) maxAll = px[0]; if (px[1] > maxAll) maxAll = px[1]; if (px[2] > maxAll) maxAll = px[2];
                }
                perLayer.Append(layer + ":" + (100.0 * nonzero / Math.Max(1, counted)).ToString("F0") + "%/" + (sum / 3.0 / Math.Max(1, counted)).ToString("F3") + " ");
                sumAll += sum; nonzeroAll += nonzero; pixelsAll += counted;
            }
            sb.Append(" pixels=" + pixelsAll + " nonzero=" + (100.0 * nonzeroAll / Math.Max(1, pixelsAll)).ToString("F1") + "% meanRGB=" + (sumAll / 3.0 / Math.Max(1, pixelsAll)).ToString("F4")
                + " maxChannel=" + maxAll.ToString("F3") + " perLayer(nonzero%/mean)=[" + perLayer + "]");
            Debug.Log(sb.ToString());
        }

        private static int BytesPerPixel(GraphicsFormat f)
        {
            switch (f)
            {
                case GraphicsFormat.B10G11R11_UFloatPack32: return 4;
                case GraphicsFormat.R8_UNorm: return 1;
                case GraphicsFormat.R16G16B16A16_SFloat: return 8;
                case GraphicsFormat.R32G32B32A32_SFloat: return 16;
                case GraphicsFormat.R8G8B8A8_UNorm: case GraphicsFormat.R8G8B8A8_SRGB: case GraphicsFormat.B8G8R8A8_UNorm: case GraphicsFormat.B8G8R8A8_SRGB: return 4;
                default: return 0;
            }
        }

        private static void Decode(NativeArray<byte> d, long o, GraphicsFormat f, float[] px)
        {
            switch (f)
            {
                case GraphicsFormat.B10G11R11_UFloatPack32:
                {
                    uint v = (uint)(d[(int)o] | d[(int)o + 1] << 8 | d[(int)o + 2] << 16 | d[(int)o + 3] << 24);
                    px[0] = SmallFloat(v & 0x7FF, 6); px[1] = SmallFloat((v >> 11) & 0x7FF, 6); px[2] = SmallFloat((v >> 22) & 0x3FF, 5); px[3] = 1; break;
                }
                case GraphicsFormat.R16G16B16A16_SFloat:
                    for (int c = 0; c < 4; c++) px[c] = Half((ushort)(d[(int)o + 2 * c] | d[(int)o + 2 * c + 1] << 8));
                    break;
                case GraphicsFormat.R32G32B32A32_SFloat:
                    for (int c = 0; c < 4; c++)
                    {
                        int b = (int)o + 4 * c;
                        px[c] = BitConverter.Int32BitsToSingle(d[b] | d[b + 1] << 8 | d[b + 2] << 16 | d[b + 3] << 24);
                    }
                    break;
                case GraphicsFormat.R8_UNorm: px[0] = px[1] = px[2] = d[(int)o] / 255f; px[3] = 1; break;
                default:
                    for (int c = 0; c < 4; c++) px[c] = d[(int)o + c] / 255f;
                    break;
            }
        }

        // Unsigned small float: 5 exponent bits, manBits mantissa bits (R11G11B10 channels have no sign bit).
        private static float SmallFloat(uint v, int manBits)
        {
            uint man = v & ((1u << manBits) - 1), exp = v >> manBits;
            if (exp == 0) return man / (float)(1 << manBits) * (float)Math.Pow(2, -14);
            if (exp == 31) return float.PositiveInfinity;
            return (1f + man / (float)(1 << manBits)) * (float)Math.Pow(2, (int)exp - 15);
        }

        private static float Half(ushort v)
        {
            int sign = v >> 15, exp = (v >> 10) & 31, man = v & 1023;
            float r = exp == 0 ? man / 1024f * (float)Math.Pow(2, -14) : exp == 31 ? float.PositiveInfinity : (1f + man / 1024f) * (float)Math.Pow(2, exp - 15);
            return sign == 1 ? -r : r;
        }
    }
}
