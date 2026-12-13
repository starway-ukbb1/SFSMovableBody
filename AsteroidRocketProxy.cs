using System;
using System.Collections.Generic;
using System.Reflection;
using SFS.Parts.Modules;
using SFS.World;
using SFS.World.Drag;
using SFS.WorldBase;
using UnityEngine;

namespace SFSMovableBody
{
    /// <summary>
    /// 安全的“热源”代理：AeroModule.HeatManager 会调用 owner 的这些成员，
    /// 天体本身没有 HeatModule，用一个 no-op 实现让原生加热链路不抛异常。
    /// </summary>
    public class DummyHeatModule : HeatModuleBase
    {
        private float temp;
        private int lastIndex;
        private float exposed;

        public override string Name => "Celestial Body";
        public override bool IsHeatShield => true;
        public override float Temperature { get => temp; set => temp = value; }
        public override int LastAppliedIndex { get => lastIndex; set => lastIndex = value; }
        public override float ExposedSurface { get => exposed; set => exposed = value; }
        public override HeatboxModule[] IgnoredHeatboxes => Array.Empty<HeatboxModule>();
        // 不会触发 OnOverheat（天体不该被“烧穿”）
        public override float HeatTolerance => float.MaxValue;

        public override void OnOverheat(bool breakup) { }
        public override void Heat() { }

        private void Awake()
        {
            valid.valid = true;
        }
    }

    /// <summary>
    /// 挂到代理火箭上的原生 AeroModule 子类。
    ///
    /// 关键点（旧轻量版失败的原因）：
    /// 1) Location.position 必须是“相对父天体”的坐标 —— planet.GetLocation(t) 直接给出，
    ///    绝不能用 GetSolarSystemPosition()（那是太阳系绝对坐标，会算出 -50 亿米）。
    /// 2) GetDragSurfaces 返回的点必须是“视图局部坐标”，并且要把整个点（含中心）一起乘 rotate，
    ///    不能只旋转半径偏移（旧版只转 offset，导致外形错乱/反向）。
    /// 3) 交给原生 AeroModule.FixedUpdate 统一处理温度/激波/网格生成/朝向，不再手写坐标。
    /// </summary>
    public class AsteroidAero : AeroModule
    {
        // 面板/日志诊断用：激波中心的视图坐标 + 参考系
        public static string info = "等待注册";

        private int logTick;

        public WorldLocation location;
        public Planet planet;
        public HeatModuleBase heatOwner;

        protected override bool PhysicsMode => true;

        protected override Location GetLocation()
        {
            return location.Value;
        }

        protected override List<Surface> GetDragSurfaces(Matrix2x2 rotate)
        {
            var output = new List<Surface>();
            if (planet == null || location == null || heatOwner == null) return output;

            // 与 WorldEnvironment.UpdateViewPosition 完全一致的换算：
            // 视图坐标 = ToLocalPosition(目标太阳系绝对坐标 - 当前视角中心行星的太阳系绝对坐标)
            // 旧版只做 ToLocalPosition(GetSolarSystemPosition()) 少了减去参考行星，才画到 -50 亿米外。
            Location loc = location.Value;
            double timeNow = WorldTime.main != null ? WorldTime.main.worldTime : loc.time;
            Double2 refSolar = (WorldView.main != null && WorldView.main.ViewLocation.planet != null)
                ? WorldView.main.ViewLocation.planet.GetSolarSystemPosition(timeNow)
                : Double2.zero;
            Vector2 center = WorldView.ToLocalPosition(loc.GetSolarSystemPosition(timeNow) - refSolar);
            double radius = planet.Radius;

            if (++logTick % 90 == 0)
            {
                string viewPlanet = WorldView.main != null && WorldView.main.ViewLocation.planet != null
                    ? WorldView.main.ViewLocation.planet.codeName : "null";
                info = $"{planet.codeName}: 中心={center:F1}  父天体={loc.planet.codeName}  视角={viewPlanet}  半径={radius:F0}";
                Debug.Log("[AsteroidAero] " + info);
            }

            const int N = 36;
            var pts = new Vector2[N + 1];
            for (int i = 0; i <= N; i++)
            {
                double a = (double)i / N * Math.PI * 2.0;
                pts[i] = center + new Vector2((float)(Math.Cos(a) * radius), (float)(Math.Sin(a) * radius));
            }

            for (int i = 0; i < N; i++)
            {
                // 与 Aero_Rocket 一致：整个视图点乘 rotate，并保证 start.x < end.x
                Vector2 a = pts[i] * rotate;
                Vector2 b = pts[i + 1] * rotate;
                if (a.x > b.x) { Vector2 t = a; a = b; b = t; }
                if (a.x < b.x && a.x != b.x)
                    output.Add(new Surface(heatOwner, heatOwner.valid, new Line2(a, b)));
            }
            return output;
        }

        protected override void AddForceAtPosition(Vector2 force, Vector2 position)
        {
            // 原生计算出的气动阻力 -> 施加到天体轨道（严格动量守恒的逆运算）
            if (planet == null || planet.orbit == null) return;
            double massKg = planet.mass / Main.G;
            double dt = WorldTime.FixedDeltaTime;
            var dv = new Double2(force.x * dt / massKg, force.y * dt / massKg);
            if (double.IsNaN(dv.x) || double.IsNaN(dv.y) ||
                double.IsInfinity(dv.x) || double.IsInfinity(dv.y)) return;

            double t = WorldTime.main.worldTime;
            Location loc = planet.GetLocation(t);
            Double2 newVel = loc.velocity + dv;
            bool ok;
            Orbit o = Orbit.TryCreateOrbit(new Location(t, loc.planet, loc.position, newVel), true, false, out ok);
            if (ok && o != null)
            {
                planet.orbit = o;
                planet.trajectory = new Trajectory(o);
            }
        }

        protected override float GetMass()
        {
            // 仅用于音效用；真正的阻力在 AddForceAtPosition 里按天体质量换算
            return 1f;
        }
    }

    /// <summary>
    /// “把天体注册成火箭”：克隆一枚真正的 Rocket prefab 作为代理，
    /// 复用原生 AeroModule / AeroMesh / HeatManager / AudioModule 整条链路。
    /// 代理自身的部件渲染与碰撞全部关闭，避免出现“两个天体”。
    /// </summary>
    [DefaultExecutionOrder(-1000)]
    public class AsteroidRocketProxy : MonoBehaviour
    {
        public static AsteroidRocketProxy Active { get; private set; }
        public static string status = "未注册";

        public Rocket Rocket => proxy;
        public Rocket ProxyRocket => proxy;
        public Planet Planet => planet;

        private Rocket proxy;
        private AsteroidAero aero;
        private Planet planet;

        private static Rocket GetRocketPrefab()
        {
            Rocket prefab = null;
            try
            {
                FieldInfo f = typeof(RocketManager).GetField("prefab", BindingFlags.NonPublic | BindingFlags.Static);
                if (f != null) prefab = f.GetValue(null) as Rocket;
            }
            catch (Exception e) { Debug.LogWarning("[AsteroidRocketProxy] 读取 prefab 失败: " + e.Message); }
            if (prefab == null && PlayerController.main != null)
                prefab = PlayerController.main.player.Value as Rocket;
            return prefab;
        }

        public static bool Register(Planet target)
        {
            if (Active != null) Unregister();
            if (target == null || target.orbit == null)
            {
                status = "目标无效或无轨道";
                return false;
            }

            Rocket prefab = GetRocketPrefab();
            if (prefab == null)
            {
                status = "找不到火箭 prefab（需在飞行场景）";
                Debug.LogWarning("[AsteroidRocketProxy] " + status);
                return false;
            }

            GameObject holder = new GameObject("AsteroidRocketProxy");
            AsteroidRocketProxy mgr = holder.AddComponent<AsteroidRocketProxy>();
            Active = mgr;
            mgr.planet = target;

            try
            {
                Rocket r = UnityEngine.Object.Instantiate(prefab);
                r.gameObject.name = "ProxyRocket_" + target.codeName;
                r.transform.SetParent(holder.transform, false);
                mgr.proxy = r;

                // 关闭一切可见部件与碰撞，避免“两个天体”和物理串扰
                foreach (Renderer rend in r.GetComponentsInChildren<Renderer>(true)) rend.enabled = false;
                foreach (Collider2D col in r.GetComponentsInChildren<Collider2D>(true)) col.enabled = false;
                if (r.mapIcon != null) r.mapIcon.gameObject.SetActive(false);
                r.rb2d.simulated = false;
                // 禁用原生的 Aero_Rocket（它的表面来自火箭部件），换成我们的圆形表面版本
                Aero_Rocket native = r.aero;
                if (native == null)
                {
                    status = "火箭 prefab 上没有 Aero_Rocket，无法复用原生激波";
                    Debug.LogWarning("[AsteroidRocketProxy] " + status);
                    Unregister();
                    return false;
                }
                native.enabled = false;
                // 关闭原生物理积分，否则它每帧按重力改写 location
                if (r.physics != null) r.physics.enabled = false;
                // 关掉 Rocket 自身逻辑，避免被 GameManager 存档/清理当作真实火箭处理
                r.enabled = false;
                if (GameManager.main != null)
                {
                    GameManager.main.rockets.Remove(r);
                    GameManager.main.loadedRockets.Remove(r);
                }

                GameObject aeroGo = native.gameObject;
                aeroGo.SetActive(true); // 确保在场且 FixedUpdate 会跑
                AsteroidAero a = aeroGo.AddComponent<AsteroidAero>();
                a.location = r.location;
                a.planet = target;
                if (native != null)
                {
                    a.heatManager = native.heatManager;
                    a.burnManager = native.burnManager;
                    a.reentryEdge = native.reentryEdge;
                    a.reentryOuter = native.reentryOuter;
                    a.airflowSound = native.airflowSound;
                    a.burnSound = native.burnSound;
                }

                // AeroMesh 在 inactive 时 Start() 不跑，meshFilter.mesh 为空 -> 强制激活一次
                ForceMeshReady(a.reentryEdge);
                ForceMeshReady(a.reentryOuter);

                DummyHeatModule dh = aeroGo.AddComponent<DummyHeatModule>();
                dh.valid.valid = true;
                a.heatOwner = dh;

                if (a.heatManager == null) a.heatManager = aeroGo.AddComponent<HeatManager>();

                string missing = "";
                if (a.reentryEdge == null) missing += " reentryEdge";
                if (a.reentryOuter == null) missing += " reentryOuter";
                if (a.airflowSound == null) missing += " airflowSound";
                if (a.burnSound == null) missing += " burnSound";
                if (missing.Length > 0)
                {
                    status = "原生组件缺失:" + missing;
                    Debug.LogWarning("[AsteroidRocketProxy] " + status);
                    Unregister();
                    return false;
                }

                mgr.aero = a;
                mgr.Sync();
                status = $"已注册: {target.codeName}（原生火箭代理 + 圆形激波）";
                Debug.Log("[AsteroidRocketProxy] " + status +
                          $" meshes={(a.reentryEdge != null && a.reentryOuter != null)} heat={(a.heatManager != null)}");
                return true;
            }
            catch (Exception e)
            {
                status = "注册异常: " + e.Message;
                Debug.LogException(e);
                Unregister();
                return false;
            }
        }

        private static void ForceMeshReady(AeroMesh mesh)
        {
            if (mesh == null) return;
            GameObject go = mesh.gameObject;
            bool wasActive = go.activeSelf;
            if (!wasActive) go.SetActive(true);
            mesh.enabled = true;
            if (mesh.meshFilter == null) mesh.meshFilter = go.AddComponent<MeshFilter>();
            if (mesh.meshRenderer == null)
            {
                mesh.meshRenderer = go.AddComponent<MeshRenderer>();
                mesh.meshRenderer.sortingLayerName = "Default";
                mesh.meshRenderer.sortingOrder = 10;
            }
            if (mesh.meshFilter.mesh == null) mesh.meshFilter.mesh = new Mesh();
            mesh.meshRenderer.enabled = true;
            if (!wasActive) go.SetActive(false);
        }

        public static void Unregister()
        {
            if (Active == null) { status = "未注册"; return; }
            UnityEngine.Object.Destroy(Active.gameObject);
            Active = null;
            status = "已注销";
            Debug.Log("[AsteroidRocketProxy] 已注销代理火箭");
        }

        private void Sync()
        {
            if (planet == null || proxy == null) return;
            double t = WorldTime.main != null ? WorldTime.main.worldTime : 0.0;
            Location loc = planet.GetLocation(t);
            proxy.location.Value = loc; // 父天体相对坐标，AeroModule 正是按这个算 Height/大气
            Double2 refSolar = (WorldView.main != null && WorldView.main.ViewLocation.planet != null)
                ? WorldView.main.ViewLocation.planet.GetSolarSystemPosition(t)
                : Double2.zero;
            Vector2 lp = WorldView.ToLocalPosition(loc.GetSolarSystemPosition(t) - refSolar);
            proxy.rb2d.transform.position = new Vector3(lp.x, lp.y, 0f);
        }

        private void FixedUpdate() { Sync(); }
        private void LateUpdate() { Sync(); }

        private void OnDestroy()
        {
            if (Active == this) Active = null;
            if (proxy != null) UnityEngine.Object.Destroy(proxy.gameObject);
        }
    }
}
