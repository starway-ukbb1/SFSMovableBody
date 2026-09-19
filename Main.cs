using System;
using System.Collections.Generic;
using HarmonyLib;
using ModLoader;
using SFS.World;
using SFS.WorldBase;
using UnityEngine;

namespace SFSTriangleOrbit
{
    // mod 入口。静态构造里应用 Harmony 补丁，
    // 在世界装配期（Planet.SetupInteractions）捕获目标星球的 orbit 实例。
    public class Main : ModLoader.Mod
    {
        // ===================== 配置 =====================
        // 想让哪些星球走“混沌轨道”。codeName 区分大小写。可填多个。
        // 常见可选值：Sun / Mercury / Venus / Earth / Moon / Mars /
        //             Phobos / Deimos / Jupiter / Io / Europa / Ganymede ...
        public static readonly string[] TargetCodeNames = { "Moon" };

        // 三角形外接圆半径（米）。为 0 => 自动取该星球原本的半长轴 sma（保持原尺度）。
        public static double OverrideRadius = 0;
        // 三角形绕行周期（秒）。为 0 => 自动取该星球原本轨道周期 period。
        public static double OverridePeriod = 0;
        // 三角形整体的缓慢进动角速度（弧度/秒）。>0 时三角会边转边扭，更接近“混沌”。
        public static double PrecessionRate = 0.0;
        // 三角形初始朝向偏移（弧度）。Math.PI/2 让一个顶点朝上。
        public static double RotationOffset = Math.PI / 2.0;

        // 屏幕像素 -> 米 的换算（用于“跟随鼠标 / 画环”模式，需按游戏内缩放在面板里调）。
        public static double PixelToMeter = 2000.0;
        // ==============================================

        // 轨道模式
        public enum OrbitMode { Triangle = 0, Stop = 1, Forward = 2, MouseFollow = 3, DrawLoop = 4, ThreeBody = 5 }
        public static OrbitMode Mode = OrbitMode.Triangle;

        // 被捕获的目标 orbit 实例 -> 各自的三角形参数
        static readonly Dictionary<Orbit, TParams> targets = new Dictionary<Orbit, TParams>();
        public static readonly HashSet<Orbit> targetSet = new HashSet<Orbit>();

        // 运行期状态缓存
        static readonly Dictionary<Orbit, Double2> lastPos = new Dictionary<Orbit, Double2>();   // 上一帧“自然”位置
        static readonly Dictionary<Orbit, Double2> lastVel = new Dictionary<Orbit, Double2>();   // 上一帧“自然”速度
        static readonly Dictionary<Orbit, (double start, Double2 p0, Double2 v)> fwd = new Dictionary<Orbit, (double, Double2, Double2)>(); // 单向前进
        static readonly Dictionary<Orbit, int> loopIdx = new Dictionary<Orbit, int>();            // 画环回放计数

        // 画环采样（角度,半径），相对父天体
        public static List<(double ang, double rad)> loopSamples = new List<(double ang, double rad)>();
        public static bool drawing = false;

        // 三体状态（实验性）
        static List<Orbit> tbOrbits = new List<Orbit>();
        static List<Double2> tbPos = new List<Double2>();
        static List<Double2> tbVel = new List<Double2>();
        static bool tbInit = false;
        const double TB_G = 1e3; // 三体引力常数（实验性，按手感调）

        static Main()
        {
            try
            {
                var harmony = new Harmony("com.sfsTriangleOrbit.mod");
                harmony.PatchAll();
                Debug.Log("[SFSTriangleOrbit] Harmony 补丁已应用（Orbit.GetLocation 等）。");
                // 生成 IMGUI 控制面板
                var go = new GameObject("SFSTriangleOrbitPanel");
                go.AddComponent<ControlPanel>();
                UnityEngine.Object.DontDestroyOnLoad(go);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        // ---------- A) 世界装配期：捕获目标星球的 orbit 实例 ----------
        [HarmonyPatch(typeof(Planet), "SetupInteractions")]
        static class CapturePatch
        {
            [HarmonyPostfix]
            static void Postfix(Planet __instance)
            {
                try
                {
                    if (__instance == null || __instance.orbit == null) return;
                    bool hit = false;
                    foreach (var n in TargetCodeNames)
                        if (n == __instance.codeName) { hit = true; break; }
                    if (!hit) return;

                    double r = OverrideRadius > 0 ? OverrideRadius : __instance.orbit.sma;
                    double t = OverridePeriod > 0 ? OverridePeriod : __instance.orbit.period;
                    double offset = RotationOffset + targetSet.Count * 2.1; // 多个目标错开朝向

                    targets[__instance.orbit] = new TParams { radius = r, period = t, precession = PrecessionRate, rotation = offset };
                    targetSet.Add(__instance.orbit);
                    Debug.Log($"[SFSTriangleOrbit] 捕获目标 {__instance.codeName}：R={r:F0}m  T={t:F0}s");
                }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        // ---------- B) 核心：把椭圆位置替换成目标模式位置 ----------
        [HarmonyPatch(typeof(Orbit), "GetLocation")]
        static class GetLocationPatch
        {
            [HarmonyPrefix]
            static bool Prefix(Orbit __instance, double time, ref Location __result)
            {
                if (!targetSet.Contains(__instance)) return true;
                if (!targets.TryGetValue(__instance, out TParams p)) return true;

                // 1) 先算“自然”三角形位置/速度（用于缓存与兜底）
                double a0 = p.rotation + p.precession * time;
                Double2[] v = new Double2[3];
                for (int k = 0; k < 3; k++)
                    v[k] = Double2.CosSin(a0 + Math.PI / 2.0 + k * (2.0 * Math.PI / 3.0), p.radius);
                double phase = time / p.period; phase -= Math.Floor(phase);
                double seg = phase * 3.0;
                int i = ((int)seg) % 3;
                double local = seg - Math.Floor(seg);
                Double2 p0 = v[i], p1 = v[(i + 1) % 3];
                Double2 naturalPos = p0 + (p1 - p0) * local;
                Double2 edge = p1 - p0;
                Double2 naturalVel = edge.normalized * (3.0 * edge.magnitude / p.period);

                // 非停止/前进模式下，缓存“自然”状态（供停止冻结、三体初值使用）
                if (Mode != OrbitMode.Stop)
                {
                    lastPos[__instance] = naturalPos;
                    lastVel[__instance] = naturalVel;
                }

                Double2 pos, vel;
                switch (Mode)
                {
                    case OrbitMode.Triangle:
                        pos = naturalPos; vel = naturalVel; break;

                    case OrbitMode.Stop: // 冻结在最后一帧位置
                        pos = lastPos.TryGetValue(__instance, out var sp) ? sp : naturalPos;
                        vel = Double2.zero; break;

                    case OrbitMode.Forward: // 单向匀速直线前进
                        if (!fwd.TryGetValue(__instance, out var f))
                        { f = (time, naturalPos, naturalVel); fwd[__instance] = f; }
                        pos = f.p0 + f.v * (time - f.start);
                        vel = f.v; break;

                    case OrbitMode.MouseFollow: // 始终指向鼠标方向、固定半径
                        {
                            Vector2 mp = UnityEngine.Input.mousePosition;
                            Vector2 c = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
                            double ang = Math.Atan2(mp.y - c.y, mp.x - c.x);
                            pos = Double2.CosSin(ang, p.radius);
                            vel = Double2.zero; break;
                        }

                    case OrbitMode.DrawLoop: // 回放鼠标画的闭合环
                        if (loopSamples.Count < 2) { pos = naturalPos; vel = Double2.zero; }
                        else
                        {
                            int idx = loopIdx.TryGetValue(__instance, out int k) ? k : 0;
                            idx = (idx + 1) % loopSamples.Count;
                            loopIdx[__instance] = idx;
                            var s = loopSamples[idx];
                            pos = Double2.CosSin(s.ang, s.rad);
                            vel = Double2.zero;
                        }
                        break;

                    case OrbitMode.ThreeBody: // 多体相互引力积分（实验性）
                        if (tbInit && tbOrbits.Contains(__instance))
                        {
                            int ti = tbOrbits.IndexOf(__instance);
                            pos = tbPos[ti]; vel = tbVel[ti];
                        }
                        else { pos = naturalPos; vel = naturalVel; }
                        break;

                    default:
                        pos = naturalPos; vel = naturalVel; break;
                }

                __result = new Location(time, __instance.Planet, pos, vel);
                return false;
            }
        }

        // ---------- C) 兜底：关掉目标轨道的时间 warp 自动暂停 ----------
        [HarmonyPatch(typeof(Orbit), "GetStopTimewarpTime")]
        static class StopTimewarpPatch
        {
            [HarmonyPrefix]
            static bool Prefix(Orbit __instance, ref double __result)
            {
                if (!targetSet.Contains(__instance)) return true;
                __result = double.PositiveInfinity; return false;
            }
        }

        // ---------- D) 兜底：目标轨道不做遭遇/SOI 重算 ----------
        [HarmonyPatch(typeof(Orbit), "UpdateEncounters")]
        static class UpdateEncountersPatch
        {
            [HarmonyPrefix]
            static bool Prefix(Orbit __instance, ref bool __result)
            {
                if (!targetSet.Contains(__instance)) return true;
                __result = false; return false;
            }
        }

        // ---------- 三体积分（实验性，每帧在面板 Update 里调用） ----------
        public static void StepThreeBody(float dt)
        {
            if (!tbInit)
            {
                tbOrbits = new List<Orbit>(targetSet);
                tbPos = new List<Double2>(); tbVel = new List<Double2>();
                foreach (var o in tbOrbits)
                {
                    tbPos.Add(lastPos.TryGetValue(o, out var pp) ? pp : Double2.zero);
                    tbVel.Add(lastVel.TryGetValue(o, out var vv) ? vv : Double2.zero);
                }
                tbInit = true;
                Debug.Log($"[SFSTriangleOrbit] 三体初始化：{tbOrbits.Count} 个天体");
            }
            int n = tbPos.Count;
            if (n < 2) return;
            var acc = new Double2[n];
            for (int a = 0; a < n; a++)
            {
                Double2 aa = Double2.zero;
                for (int b = 0; b < n; b++)
                {
                    if (a == b) continue;
                    Double2 d = tbPos[b] - tbPos[a];
                    double r2 = d.x * d.x + d.y * d.y + 1e6; // 软化，避免奇点
                    double r = Math.Sqrt(r2);
                    aa += d * (TB_G / (r2 * r)); // ~ G * d / r^3
                }
                acc[a] = aa;
            }
            // 半隐式欧拉（_symplectic_），稳定一点
            for (int a = 0; a < n; a++)
            {
                tbVel[a] += acc[a] * dt;
                tbPos[a] += tbVel[a] * dt;
            }
        }

        // 切换模式时的清理
        public static void OnModeChanged(OrbitMode m)
        {
            Mode = m;
            fwd.Clear(); loopIdx.Clear(); tbInit = false;
            if (m != OrbitMode.DrawLoop) { loopSamples.Clear(); drawing = false; }
            Debug.Log($"[SFSTriangleOrbit] 模式切换 -> {m}");
        }

        // 画环收尾：闭合 + 重新均匀采样（容错：填补大间隙）
        public static void FinalizeLoop()
        {
            if (loopSamples.Count < 2) return;
            // 克隆一份便于遍历
            var src = new List<(double ang, double rad)>(loopSamples);
            var outp = new List<(double ang, double rad)>();
            outp.Add(src[0]);
            for (int k = 1; k < src.Count; k++)
            {
                var prev = outp[outp.Count - 1];
                var cur = src[k];
                double dAng = Math.Abs(NormAng(cur.ang - prev.ang));
                // 角度跳变超过 0.25rad 视为“断点”，插入 4 个插值点做容错填补
                if (dAng > 0.25)
                {
                    for (int s = 1; s <= 4; s++)
                    {
                        double t = s / 5.0;
                        double ang = prev.ang + NormAng(cur.ang - prev.ang) * t;
                        double rad = prev.rad + (cur.rad - prev.rad) * t;
                        outp.Add((ang, rad));
                    }
                }
                outp.Add(cur);
            }
            // 闭合：把首点接回末尾（若首末差距大也插补）
            var first = outp[0];
            var lastp = outp[outp.Count - 1];
            if (Math.Abs(NormAng(first.ang - lastp.ang)) > 0.25 || Math.Abs(first.rad - lastp.rad) > 2000)
            {
                for (int s = 1; s <= 4; s++)
                {
                    double t = s / 5.0;
                    double ang = lastp.ang + NormAng(first.ang - lastp.ang) * t;
                    double rad = lastp.rad + (first.rad - lastp.rad) * t;
                    outp.Add((ang, rad));
                }
            }
            loopSamples = outp;
            loopIdx.Clear();
            Debug.Log($"[SFSTriangleOrbit] 画环收尾：{loopSamples.Count} 个采样点（已闭合+容错填补）");
        }

        public static double NormAng(double a) { while (a > Math.PI) a -= 2 * Math.PI; while (a < -Math.PI) a += 2 * Math.PI; return a; }

        // 每个被捕获目标的三角形参数
        class TParams
        {
            public double radius;
            public double period;
            public double precession;
            public double rotation;
        }

        // ---------- Mod 元数据 ----------
        public override string ModNameID => "SFSTriangleOrbit";
        public override string DisplayName => "三角形混沌轨道";
        public override string Author => "SFS-Hakino";
        public override string ModVersion => "0.2.0";
        public override string MinimumGameVersionNecessary => "1.0";
        public override string Description =>
            "把指定星球的开普勒椭圆轨道替换成混沌轨道：三角形 / 停止 / 单向前进 / 跟随鼠标 / 画闭合环 / 三体引力。" +
            "改 Main.cs 顶部 TargetCodeNames 选星球；面板可拖动，默认右上角。";
    }

    // ---------- IMGUI 可拖动控制面板（默认右上角） ----------
    public class ControlPanel : MonoBehaviour
    {
        Rect rect = new Rect(0, 0, 300, 360);
        readonly string[] modes = { "三角", "停止", "前进", "跟鼠标", "画环", "三体" };
        bool initialized = false;
        Vector2 scroll;

        void EnsureInit() { if (!initialized) { rect.x = Screen.width - 320; rect.y = 20; initialized = true; } }

        void OnGUI()
        {
            EnsureInit();
            rect = GUILayout.Window(98765, rect, Draw, "混沌轨道控制 v0.2");
        }

        void Draw(int id)
        {
            Main.OrbitMode cur = Main.Mode;
            int sel = (int)cur;
            int newSel = GUILayout.SelectionGrid(sel, modes, 3);
            if (newSel != sel) Main.OnModeChanged((Main.OrbitMode)newSel);

            GUILayout.Space(6);
            switch (Main.Mode)
            {
                case Main.OrbitMode.Triangle:
                    Main.OverrideRadius = Slider("半径(km)", Main.OverrideRadius, 0, 2_000_000, 1000);
                    Main.OverridePeriod = Slider("周期(h)", Main.OverridePeriod, 0, 5_000_000, 3600);
                    Main.PrecessionRate = Slider("进动(rad/s)", Main.PrecessionRate, 0, 0.02, 0.0001);
                    Main.RotationOffset = Slider("朝向(rad)", Main.RotationOffset, 0, Math.PI * 2, 0.05);
                    break;
                case Main.OrbitMode.Forward:
                    Main.OverrideRadius = Slider("参考半径(km)", Main.OverrideRadius, 0, 2_000_000, 1000);
                    GUILayout.Label("前进方向=当前轨道速度方向，速度=当前轨道速度");
                    break;
                case Main.OrbitMode.MouseFollow:
                    Main.OverrideRadius = Slider("半径(km)", Main.OverrideRadius, 0, 2_000_000, 1000);
                    GUILayout.Label("星球会始终指向鼠标方向");
                    break;
                case Main.OrbitMode.DrawLoop:
                    Main.PixelToMeter = Slider("像素→米", Main.PixelToMeter, 200, 20000, 100);
                    GUILayout.Label(Main.drawing ? "正在绘制…松开鼠标完成" : "按住鼠标左键绕中心画一圈");
                    GUILayout.Label($"已采样 {Main.loopSamples.Count} 点");
                    break;
                case Main.OrbitMode.ThreeBody:
                    GUILayout.Label("目标星球互相引力积分（实验性）");
                    GUILayout.Label($"参与天体数：{Main.targetSet.Count}");
                    break;
                case Main.OrbitMode.Stop:
                    GUILayout.Label("星球冻结在当前位置");
                    break;
            }
            GUILayout.Space(6);
            GUILayout.Label("目标：" + string.Join(",", Main.TargetCodeNames));
            GUI.DragWindow();
        }

        double Slider(string label, double val, double min, double max, double step)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, GUILayout.Width(110));
            double nv = GUILayout.HorizontalSlider((float)val, (float)min, (float)max);
            GUILayout.Label(nv.ToString("F0"), GUILayout.Width(60));
            GUILayout.EndHorizontal();
            // 吸附到步长，避免抖动
            return Math.Round(nv / step) * step;
        }

        void Update()
        {
            // 画环：按住左键采集，松开收尾
            if (Main.Mode == Main.OrbitMode.DrawLoop)
            {
                if (UnityEngine.Input.GetMouseButton(0))
                {
                    if (!Main.drawing) { Main.drawing = true; Main.loopSamples.Clear(); }
                    Vector2 mp = UnityEngine.Input.mousePosition;
                    Vector2 c = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
                    double ang = Math.Atan2(mp.y - c.y, mp.x - c.x);
                    double rad = Vector2.Distance(mp, c) * Main.PixelToMeter;
                    if (Main.loopSamples.Count == 0)
                        Main.loopSamples.Add((ang, rad));
                    else
                    {
                        var last = Main.loopSamples[Main.loopSamples.Count - 1];
                        if (Math.Abs(Main.NormAng(ang - last.ang)) > 0.04 || Math.Abs(rad - last.rad) > 2000)
                            Main.loopSamples.Add((ang, rad));
                    }
                }
                else if (Main.drawing)
                {
                    Main.drawing = false;
                    Main.FinalizeLoop();
                }
            }

            // 三体：每帧积分
            if (Main.Mode == Main.OrbitMode.ThreeBody)
                Main.StepThreeBody(Time.deltaTime);
        }
    }
}
