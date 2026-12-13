using System;
using System.Collections.Generic;
using HarmonyLib;
using SFS.Parts.Modules;
using SFS.World;
using SFS.WorldBase;
using UnityEngine;

namespace SFSMovableBody
{
    /// <summary>
    /// 可动天体 Mod（SFS 1.7）—— 严格动量守恒版
    ///
    /// 火箭引擎在星球表面点火时，推力被地面约束，其反作用冲量按动量守恒施加到星球：
    ///     引擎合力 F（游戏单位 kN = t·m/s²）
    ///     冲量       J = F · dt                （N·s，1 kN = 1000 N）
    ///     星球质量   M = GM / G                （planet.mass = GM，单位 m³/s²）
    ///     星球 Δv    = -J / M = -F · dt · G / GM
    /// 因此推力越大、持续越久、星球越轻 → 轨道改变越明显（真实的质量依赖）。
    /// 冲量累加到星球当前轨道速度后，用 new Orbit(...) 重建开普勒轨道，
    /// 地图轨迹 / 引力环境 / 后续演化全部真实改变。
    /// </summary>
    public class Main : ModLoader.Mod
    {
        // ===================== 物理常数 =====================
        // 万有引力常数 G（m³/(kg·s²)）。用真实值把星球的 GM 换算成真实质量 M = GM/G。
        public static readonly double G = 6.67430e-11;

        // 推力放大系数：1.0 = 严格物理（火箭推力相对天体质量极小，几乎推不动）。
        // >1 = 游戏化夸张，仅为可玩性，非真实物理。默认 1.0 保持物理正确。
        public static double ThrustScale = 1.0;
        // ====================================================

        // 哪些星球可以被推动。codeName 区分大小写；留空=允许推动任意星球。
        public static string[] TargetCodeNames = { "Moon" };

        // 接触判定用游戏原生的 Rocket.IsOnSurface（rb2d.GetContacts 检测 "Celestial Body" 层），
        // 只有真正接触地表才算推动；接触时所在星球直接取 location.planet.Value。
        // 反射 getter（IsOnSurface 是 private 属性），静态缓存一次。
        private static readonly System.Reflection.MethodInfo isOnSurfaceGetter =
            AccessTools.PropertyGetter(typeof(Rocket), "IsOnSurface");

        private static bool RocketOnSurface(Rocket r)
        {
            if (isOnSurfaceGetter == null) return false;
            try { return (bool)isOnSurfaceGetter.Invoke(r, null); }
            catch { return false; }
        }

        // 本帧每个火箭累加到的引擎合力（ThrustBase.GetThrustForce 的 postfix 填充）
        internal static readonly Dictionary<Rocket, Vector2> frameThrust = new Dictionary<Rocket, Vector2>();

        // 被推动过的星球 -> 原始轨道备份（用于"重置轨道"）
        internal static readonly Dictionary<Planet, Orbit> originalOrbits = new Dictionary<Planet, Orbit>();

        // 每个星球累计施加的 Δv（m/s），用于面板显示
        internal static readonly Dictionary<Planet, Double2> appliedDv = new Dictionary<Planet, Double2>();

        // 最近一次推动的日志（面板显示）
        internal static string lastPushInfo = "尚未推动";

        // 天体再入激波读数（由 AsteroidShockwave 更新）
        internal static string shockInfo = "激波：未激活";

        // 星球扫描结果：name -> 描述（可推/不可推 + 质量）
        internal static readonly List<string> scanResults = new List<string>();

        // 扫描当前世界全部星球，报告哪些可推（基于 orbit/parentBody 是否存在）
        internal static void ScanAllPlanets()
        {
            scanResults.Clear();
            try
            {
                var loader = SFS.Base.planetLoader;
                if (loader == null || loader.planets == null)
                {
                    scanResults.Add("planetLoader 未就绪（需先进入飞行世界）");
                    return;
                }
                int pushable = 0, blocked = 0;
                foreach (var kv in loader.planets)
                {
                    Planet p = kv.Value;
                    if (p == null) continue;
                    bool canPush = p.orbit != null && p.parentBody != null;
                    double massKg = p.mass / G;
                    string tag = canPush ? "✅可推" : "❌不可推(无轨道/父天体)";
                    scanResults.Add($"{p.codeName,-20} {tag}  M={massKg:E2} kg");
                    if (canPush) pushable++; else blocked++;
                }
                scanResults.Insert(0, $"共 {pushable + blocked} 个：可推 {pushable}，不可推 {blocked}（通常只有 Sun）");
            }
            catch (Exception e)
            {
                scanResults.Add("扫描异常: " + e.Message);
                Debug.LogException(e);
            }
        }

        static Main()
        {
            // 面板创建放在补丁之外：即使某个 Harmony 补丁失败，面板也能出现便于诊断。
            try
            {
                var go = new GameObject("SFSMovableBodyPanel");
                go.AddComponent<ControlPanel>();
                go.AddComponent<AsteroidShockwave>();
                UnityEngine.Object.DontDestroyOnLoad(go);
            }
            catch (Exception e) { Debug.LogException(e); }

            try
            {
                var harmony = new Harmony("com.sfs.movablebody.mod");
                // 注意：不要用 PatchAll()。ThrustBase.GetThrustForce 是抽象方法（无 IL body），
                // Harmony 无法 patch 会抛 "Method has no body"，导致整个静态构造中断。
                // 这里手动 patch 具体方法。
                harmony.Patch(
                    AccessTools.Method(typeof(EngineModule), "GetThrustForce"),
                    postfix: new HarmonyMethod(typeof(GetThrustForcePatch), "Postfix"));
                harmony.Patch(
                    AccessTools.Method(typeof(Rocket), "ApplyThrust"),
                    postfix: new HarmonyMethod(typeof(ApplyThrustPatch), "Postfix"));
                Debug.Log("[SFSMovableBody] Harmony 补丁已应用（EngineModule.GetThrustForce / Rocket.ApplyThrust）。");
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                lastPushInfo = "补丁应用失败，请看 Player.log";
            }
        }

        // ---------- A) 累加本帧引擎合力 ----------
        // 1.7 里实际引擎 EngineModule.GetThrustForce() 返回推力（override，有方法体），
        // Rocket.ApplyThrust() 把它们汇总后施加到火箭刚体。这里按所属 Rocket 先累加一份。
        static class GetThrustForcePatch
        {
            public static void Postfix(EngineModule __instance, ref Vector2 __result)
            {
                try
                {
                    Rocket r = __instance.Rocket;
                    if (r == null) return;
                    // 代码生成的“小行星火箭”不参与动量守恒补丁，避免与原生物理互博造成卡顿
                    if (r.rocketName != null && r.rocketName.StartsWith("AsteroidBody_")) return;
                    Vector2 cur;
                    frameThrust.TryGetValue(r, out cur);
                    frameThrust[r] = cur + __result;
                }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        // ---------- B) 把反作用冲量按动量守恒施加到星球轨道 ----------
        static class ApplyThrustPatch
        {
            public static void Postfix(Rocket __instance)
            {
                try
                {
                    // 生成的小行星火箭跳过：它有自己的原生刚体物理，补丁再推星球会双份计算
                    if (__instance.rocketName != null && __instance.rocketName.StartsWith("AsteroidBody_")) return;
                    Vector2 thrust;
                    if (!frameThrust.TryGetValue(__instance, out thrust)) return;
                    frameThrust.Remove(__instance);
                    if (thrust == Vector2.zero) return;

                    // 火箭当前所在星球（WorldLocation.planet 是 Planet_Local，取 .Value）
                    var wl = __instance.location;
                    Planet planet = wl.planet.Value;
                    if (planet == null || planet.orbit == null || planet.parentBody == null) return;

                    // 只推允许列表里的星球
                    if (!IsTarget(planet.codeName)) return;

                    // 真实接触判定：火箭必须真正接触地表（游戏原生 IsOnSurface），
                    // 而不是"高度小于阈值"——那样飞过上空会误判。
                    if (!RocketOnSurface(__instance)) return;

                    // 记录原始轨道（供重置）
                    if (!originalOrbits.ContainsKey(planet))
                        originalOrbits[planet] = planet.orbit;

                    // ---- 严格动量守恒 ----
                    // 星球质量 M(kg) = GM / G，其中 planet.mass 是 GM（m³/s²）
                    double massKg = planet.mass / G;
                    // 引擎合力 F（GetThrustForce 返回值，单位 kN = t·m/s²）；换成 N 乘 1000。
                    // 冲量 J = F·dt；星球获得 Δv = J / M。
                    // 方向：按当前玩法约定取 +F（引擎推力方向），已按需求反转 180°。
                    double dt = Time.fixedDeltaTime;
                    double factor = 1000.0 * dt / massKg * ThrustScale; // >0
                    Double2 dv = new Double2(thrust.x * factor, thrust.y * factor);

                    ApplyPlanetDeltaV(planet, dv, thrust.magnitude, massKg);
                }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        // ---------- 核心：给星球轨道施加 Δv 并重建轨道 ----------
        internal static void ApplyPlanetDeltaV(Planet planet, Double2 dv, double thrustKN, double massKg)
        {
            double t = WorldTime.main.worldTime;
            Location loc = planet.GetLocation(t);          // 相对父天体的当前位置/速度
            Double2 newVel = loc.velocity + dv;

            // 用"当前位置 + 新速度"重建开普勒轨道（calculateEncounters=false 避免昂贵的遭遇搜索）
            bool success;
            Orbit newOrbit = Orbit.TryCreateOrbit(new Location(t, loc.planet, loc.position, newVel), true, false, out success);
            if (!success || newOrbit == null)
            {
                lastPushInfo = $"{planet.codeName}: 轨道重建失败（速度/位置异常）";
                return;
            }

            planet.orbit = newOrbit;
            planet.trajectory = new Trajectory(newOrbit);

            Double2 total;
            appliedDv.TryGetValue(planet, out total);
            appliedDv[planet] = total + dv;

            // 物理读数：以当前推力，改变 1 m/s 需要的时间（秒）
            double accel = (thrustKN * 1000.0) / massKg;   // m/s²
            double secPerMs = accel > 0 ? 1.0 / accel : double.PositiveInfinity;
            lastPushInfo = $"{planet.codeName}\n" +
                           $"质量 M={massKg:E3} kg (GM={planet.mass:E3})\n" +
                           $"引擎合力={thrustKN:F1} kN → 加速度={accel:E2} m/s²\n" +
                           $"本帧Δv={dv.magnitude:E2}  累计Δv={appliedDv[planet].magnitude:E2} m/s\n" +
                           $"sma={newOrbit.sma:E4} m  ecc={newOrbit.ecc:F4}\n" +
                           $"改变 1 m/s 需 {secPerMs:E2} s";
        }

        // ---------- 重置：恢复原始轨道 ----------
        internal static void ResetPlanet(Planet planet)
        {
            Orbit orig;
            if (!originalOrbits.TryGetValue(planet, out orig)) return;
            planet.orbit = orig;
            planet.trajectory = new Trajectory(orig);
            appliedDv[planet] = Double2.zero;
            lastPushInfo = $"{planet.codeName}: 已重置到原始轨道";
        }

        internal static bool IsTarget(string codeName)
        {
            if (TargetCodeNames == null || TargetCodeNames.Length == 0) return true; // 留空=全部允许
            for (int i = 0; i < TargetCodeNames.Length; i++)
                if (TargetCodeNames[i] == codeName) return true;
            return false;
        }

        // ---------- Mod 元数据 ----------
        public override string ModNameID => "SFSMovableBody";
        public override string DisplayName => "可动天体（火箭推动·动量守恒）";
        public override string Author => "starway";
        public override string ModVersion => "1.0.0";
        public override string MinimumGameVersionNecessary => "1.7";
        public override string Description =>
            "火箭在星球表面点火，按真实动量守恒（Δv=-F·dt·G/GM）改变星球轨道。质量越大越难推动。面板调目标星球/贴地阈值/推力放大/重置。";
    }

    // ---------- IMGUI 控制面板 ----------
    public class ControlPanel : MonoBehaviour
    {
        Rect rect = new Rect(0, 0, 400, 900);
        bool initialized = false;
        Vector2 scroll;
        Vector2 scan;
        string targetText = "Moon";
        string scaleText = "1";
        string shockTargetText = "Phobos";

        void EnsureInit()
        {
            if (!initialized)
            {
                rect.x = Screen.width - 420;
                rect.y = 20;
                targetText = Main.TargetCodeNames != null ? string.Join(",", Main.TargetCodeNames) : "";
                scaleText = Main.ThrustScale.ToString();
                shockTargetText = AsteroidShockwave.TargetCodeName;
                initialized = true;
            }
        }

        void OnGUI()
        {
            EnsureInit();
            rect = GUILayout.Window(424242, rect, Draw, "可动天体 v0.1 · 动量守恒");
        }

        void Draw(int id)
        {
            GUILayout.Label("可推动的星球 codeName（逗号分隔，留空=全部）");
            targetText = GUILayout.TextField(targetText);
            GUILayout.Label("推力放大（1=严格物理；>1=非物理夸张）");
            scaleText = GUILayout.TextField(scaleText);

            if (GUILayout.Button("应用配置"))
            {
                try
                {
                    var parts = targetText.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < parts.Length; i++) parts[i] = parts[i].Trim();
                    Main.TargetCodeNames = parts;
                    double s; if (double.TryParse(scaleText, out s)) Main.ThrustScale = s;
                    Debug.Log($"[SFSMovableBody] 配置: 目标=[{targetText}] 放大={Main.ThrustScale}");
                }
                catch (Exception e) { Debug.LogException(e); }
            }
            if (GUILayout.Button("设为【全部可推】(39个，Sun除外)"))
            {
                targetText = "";
                Main.TargetCodeNames = new string[0];
                Debug.Log("[SFSMovableBody] 目标=全部可推（留空）");
            }

            GUILayout.Space(6);
            if (GUILayout.Button("扫描当前世界全部星球（可推性/质量）"))
                Main.ScanAllPlanets();
            if (Main.scanResults.Count > 0)
            {
                scan = GUILayout.BeginScrollView(scan, GUILayout.Height(150));
                foreach (var line in Main.scanResults)
                    GUILayout.Label(line);
                GUILayout.EndScrollView();
            }

            GUILayout.Space(8);
            GUILayout.Label("── 最近一次推动（真实物理读数）──");
            GUILayout.Label(Main.lastPushInfo);

            if (GUILayout.Button("清除累计 Δv 记录"))
                Main.appliedDv.Clear();

            GUILayout.Space(6);
            GUILayout.Label("被推动过的星球（点按钮恢复原轨道）：");
            scroll = GUILayout.BeginScrollView(scroll, GUILayout.Height(110));
            var toReset = new List<Planet>();
            foreach (var kv in Main.originalOrbits)
            {
                Planet p = kv.Key;
                if (p == null) continue;
                Double2 d; Main.appliedDv.TryGetValue(p, out d);
                if (GUILayout.Button($"{p.codeName}  累计Δv={d.magnitude:E2} m/s  [重置]"))
                    toReset.Add(p);
            }
            GUILayout.EndScrollView();
            foreach (var p in toReset) Main.ResetPlanet(p);

            GUILayout.Space(8);
            GUILayout.Label("── 代码生成小行星部件（新路线）──");
            GUILayout.Label("目标 codeName（与下方激波目标共用）");
            if (GUILayout.Button("生成小行星部件（注册到 parts）"))
            {
                AsteroidPartFactory.BuildAndRegister(AsteroidShockwave.FindPlanet(shockTargetText.Trim()));
            }
            if (GUILayout.Button("生成测试部件（放在玩家旁 250m）"))
            {
                AsteroidPartFactory.SpawnTestRocket(AsteroidShockwave.FindPlanet(shockTargetText.Trim()));
            }
            GUILayout.Label(AsteroidPartFactory.status);

            GUILayout.Space(6);
            GUILayout.Label("── 天体再入激波（轻量版·旧）──");
            GUILayout.BeginHorizontal();
            AsteroidShockwave.Enabled = GUILayout.Toggle(AsteroidShockwave.Enabled, "启用");
            AsteroidShockwave.ForceCenterAtPlayer = GUILayout.Toggle(AsteroidShockwave.ForceCenterAtPlayer, "画在火箭处(调试)");
            GUILayout.EndHorizontal();
            shockTargetText = GUILayout.TextField(shockTargetText);
            if (GUILayout.Button("设置激波目标天体"))
            {
                AsteroidShockwave.TargetCodeName = shockTargetText.Trim();
                Debug.Log($"[AsteroidShockwave] 目标设为 {AsteroidShockwave.TargetCodeName}");
            }
            GUILayout.Label(Main.shockInfo);

            GUILayout.Space(6);
            GUILayout.Label("用法：火箭真正接触星球表面 → 引擎点火 → 按动量守恒推动星球。");
            GUILayout.Label("（用游戏原生接触判定，飞过上空不会误触发）");
            GUILayout.Label("严格物理下推力极小、几乎推不动；想明显看到效果请把推力放大调大（非物理）。");

            GUI.DragWindow();
        }
    }
}
